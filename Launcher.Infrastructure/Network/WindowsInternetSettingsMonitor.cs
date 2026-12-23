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
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Network;

internal interface ISystemProxyChangeMonitor : IDisposable
{
    void Start(Action onChanged);
}

/// <summary>
/// 后台监听 Windows 当前用户的 <c>Internet Settings</c> 注册表键值变更，
/// 在系统代理开关、端口或 PAC 变更时通知上层刷新代理快照。
/// </summary>
internal sealed class WindowsInternetSettingsMonitor : ISystemProxyChangeMonitor
{
    private const string InternetSettingsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const uint RegNotifyChangeName = 0x00000001;
    private const uint RegNotifyChangeLastSet = 0x00000004;
    private const uint RegNotifyThreadAgnostic = 0x10000000;

    private readonly ILogger? logger;
    private readonly object gate = new();

    private RegistryKey? internetSettingsKey;
    private AutoResetEvent? changeEvent;
    private RegisteredWaitHandle? registeredWaitHandle;
    private Action? onChangedCallback;
    private bool started;
    private bool disposed;

    public WindowsInternetSettingsMonitor(ILogger? logger = null)
    {
        this.logger = logger;
    }

    public void Start(Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);

        if (!OperatingSystem.IsWindows())
            return;

        lock (gate)
        {
            if (disposed || started)
                return;

            try
            {
                var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: false);
                if (key is null)
                {
                    logger?.LogDebug("Windows Internet Settings registry key is unavailable; passive proxy monitoring is disabled.");
                    return;
                }

                internetSettingsKey = key;
                changeEvent = new AutoResetEvent(false);
                onChangedCallback = onChanged;
                started = true;

                if (!ArmNotificationLocked())
                {
                    CleanupLocked();
                }
            }
            catch (Exception exception)
            {
                logger?.LogDebug(
                    exception,
                    "Failed to initialize passive Windows proxy registry monitoring; explicit refresh remains active.");
                CleanupLocked();
            }
        }
    }

    private bool ArmNotificationLocked()
    {
        if (disposed || internetSettingsKey is null || changeEvent is null)
            return false;

        var keyHandle = internetSettingsKey.Handle;
        if (keyHandle.IsInvalid || keyHandle.IsClosed)
            return false;

        var status = RegNotifyChangeKeyValue(
            keyHandle,
            watchSubtree: false,
            RegNotifyChangeName | RegNotifyChangeLastSet | RegNotifyThreadAgnostic,
            changeEvent.SafeWaitHandle,
            asynchronous: true);
        if (status != 0)
        {
            logger?.LogDebug("RegNotifyChangeKeyValue failed with Win32 status {StatusCode}; stopping passive proxy monitor.", status);
            return false;
        }

        registeredWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            changeEvent,
            OnRegistryNotification,
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: true);
        return true;
    }

    private void OnRegistryNotification(object? state, bool timedOut)
    {
        Action? callback;
        lock (gate)
        {
            if (disposed)
                return;

            registeredWaitHandle?.Unregister(null);
            registeredWaitHandle = null;
            callback = onChangedCallback;

            if (!ArmNotificationLocked())
                CleanupLocked();
        }

        try
        {
            callback?.Invoke();
        }
        catch (Exception exception)
        {
            logger?.LogDebug(exception, "Unexpected failure while handling Windows proxy registry change notification.");
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            CleanupLocked();
        }
    }

    private void CleanupLocked()
    {
        registeredWaitHandle?.Unregister(null);
        registeredWaitHandle = null;

        // 关闭注册表句柄会立即取消未完成的异步 RegNotifyChangeKeyValue，避免退出挂起。
        internetSettingsKey?.Dispose();
        internetSettingsKey = null;

        changeEvent?.Dispose();
        changeEvent = null;
        onChangedCallback = null;
    }

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern int RegNotifyChangeKeyValue(
        SafeRegistryHandle hKey,
        [MarshalAs(UnmanagedType.Bool)] bool watchSubtree,
        uint dwNotifyFilter,
        SafeWaitHandle hEvent,
        [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}
