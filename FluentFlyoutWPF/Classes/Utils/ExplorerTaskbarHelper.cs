// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyoutWPF.Classes.Utils;

internal readonly record struct ExplorerTaskbarInfo(IntPtr MainTrayHwnd, uint ExplorerPid);

internal static class ExplorerTaskbarHelper
{
    internal static string GetWindowClassName(IntPtr hWnd)
    {
        StringBuilder sb = new(256);
        int length = GetClassName(hWnd, sb, sb.Capacity);
        return length > 0 ? sb.ToString(0, length) : string.Empty;
    }

    internal static bool IsTaskbarWindowClass(string className)
        => className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    internal static bool TryGetPrimaryTaskbarInfo(ref ExplorerTaskbarInfo cachedInfo, out ExplorerTaskbarInfo info)
    {
        if (cachedInfo.MainTrayHwnd != IntPtr.Zero && cachedInfo.ExplorerPid != 0)
        {
            uint threadId = GetWindowThreadProcessId(cachedInfo.MainTrayHwnd, out uint cachedPid);
            if (threadId != 0 && cachedPid == cachedInfo.ExplorerPid)
            {
                info = cachedInfo;
                return true;
            }
        }

        IntPtr mainTray = FindWindow("Shell_TrayWnd", null);
        uint explorerPid = 0;
        if (mainTray != IntPtr.Zero)
        {
            GetWindowThreadProcessId(mainTray, out explorerPid);
        }

        cachedInfo = new ExplorerTaskbarInfo(mainTray, explorerPid);
        info = cachedInfo;
        return mainTray != IntPtr.Zero && explorerPid != 0;
    }

    internal static List<(IntPtr Hwnd, uint ThreadId)> GetVisibleTaskbarWindows(uint explorerPid)
    {
        List<(IntPtr Hwnd, uint ThreadId)> windows = [];
        if (explorerPid == 0)
        {
            return windows;
        }

        EnumWindows((hWnd, _) =>
        {
            uint tid = GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid != explorerPid || tid == 0 || !IsWindowVisible(hWnd))
            {
                return true;
            }

            if (IsTaskbarWindowClass(GetWindowClassName(hWnd)))
            {
                windows.Add((hWnd, tid));
            }

            return true;
        }, IntPtr.Zero);

        return windows;
    }

    internal static IntPtr FindTaskbarForMonitor(IntPtr hwnd, ExplorerTaskbarInfo explorerInfo)
    {
        IntPtr targetMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (targetMonitor == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (MonitorFromWindow(explorerInfo.MainTrayHwnd, MONITOR_DEFAULTTONEAREST) == targetMonitor)
        {
            return explorerInfo.MainTrayHwnd;
        }

        List<(IntPtr Hwnd, uint ThreadId)> taskbars = GetVisibleTaskbarWindows(explorerInfo.ExplorerPid);
        foreach ((IntPtr candidate, uint _) in taskbars)
        {
            if (candidate != explorerInfo.MainTrayHwnd
                && MonitorFromWindow(candidate, MONITOR_DEFAULTTONEAREST) == targetMonitor)
            {
                return candidate;
            }
        }

        return IntPtr.Zero;
    }
}