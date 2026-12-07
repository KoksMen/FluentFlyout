// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyoutWPF.Classes.Utils;
using NLog;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FluentFlyoutWPF.Classes.Services;

public sealed partial class NativeTaskbarBridge : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const uint ContractVersion = 4;
    private const int WhGetMessage = 3;
    private const int WhMouse = 7;
    private const int WmFfntQueryMiddleDown = 0x8000 + 0x401;
    private const int WmFfntExecMiddleUp = 0x8000 + 0x402;
    private const int WmFfntQueryWheel = 0x8000 + 0x403;
    private const int WmFfntHoverHint = 0x8000 + 0x404;
    private const int ResultPassThrough = 0;
    private const int ResultIntercept = 1;
    private const string DllFileName = "FluentFlyout.NativeTaskbar.dll";
    private const string SharedMemPrefix = @"Local\FluentFlyout_NativeTaskbar_";
    private const string ShutdownEventPrefix = @"Local\FluentFlyout_NativeTaskbar_Shutdown_";

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FfntSharedConfig
    {
        public uint ContractVersion;
        public uint HostProcessId;
        public ulong IpcWindowHandle;
        public int Enabled;
        public int WheelEnabled;
        public int FailOpen;
        public int ShutdownRequested;
        public int ActiveCallbacks;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr LoadLibrary(string lpLibFileName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeLibrary(IntPtr hModule);

    [LibraryImport("kernel32.dll", EntryPoint = "GetProcAddress", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static partial IntPtr SetWindowsHookEx(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(IntPtr hhk);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GetContractVersionDelegate();

    private static readonly object ActiveInstancesLock = new();
    private static readonly List<WeakReference<NativeTaskbarBridge>> ActiveInstances = new();

    private readonly Func<Point, int, bool> _onQueryMiddleDown;
    private readonly Action<int> _onExecMiddleUp;
    private readonly Func<Point, int, bool>? _onQueryWheel;
    private readonly Action<Point>? _onHoverHint;
    private bool _middleClickEnabled = true;
    private bool _wheelEnabled;

    private HwndSource? _ipcSource;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _mmfView;
    private EventWaitHandle? _shutdownEvent;
    private IntPtr _nativeModule;
    private readonly List<(IntPtr Handle, uint ThreadId)> _hooks = [];
    private bool _isDisposed;

    public bool IsActive => _hooks.Count > 0;
    public string? LastErrorReason { get; private set; }

    public NativeTaskbarBridge(
        Func<Point, int, bool> onQueryMiddleDown,
        Action<int> onExecMiddleUp,
        Func<Point, int, bool>? onQueryWheel = null,
        Action<Point>? onHoverHint = null)
    {
        _onQueryMiddleDown = onQueryMiddleDown;
        _onExecMiddleUp = onExecMiddleUp;
        _onQueryWheel = onQueryWheel;
        _onHoverHint = onHoverHint;
        lock (ActiveInstancesLock)
        {
            ActiveInstances.Add(new WeakReference<NativeTaskbarBridge>(this));
        }
    }

    /// <summary>
    /// Transitions all active native taskbar bridges to fail-open, restores handlers, and unloads the native DLL.
    /// </summary>
    public static void PrepareAllForShutdown()
    {
        List<NativeTaskbarBridge> toStop = new();
        lock (ActiveInstancesLock)
        {
            for (int i = ActiveInstances.Count - 1; i >= 0; i--)
            {
                if (ActiveInstances[i].TryGetTarget(out var bridge))
                {
                    toStop.Add(bridge);
                }
                else
                {
                    ActiveInstances.RemoveAt(i);
                }
            }
        }

        foreach (var bridge in toStop)
        {
            try
            {
                bridge.Stop();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[NativeTaskbar] Error stopping bridge during shutdown preparation.");
            }
        }
    }

    public static bool IsSafeModeRequested()
    {
        return Environment.GetCommandLineArgs()
            .Any(arg => string.Equals(arg, "--safe-mode", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsSupportedEnvironment(out string? reason)
    {
        if (IsSafeModeRequested())
        {
            reason = "Safe mode is active (--safe-mode).";
            return false;
        }

        if (!Environment.Is64BitProcess || RuntimeInformation.OSArchitecture != Architecture.X64)
        {
            reason = "Native taskbar integration requires x64.";
            return false;
        }

        if (Environment.OSVersion.Platform != PlatformID.Win32NT || Environment.OSVersion.Version.Build < 22000)
        {
            reason = "Native taskbar integration requires Windows 11.";
            return false;
        }

        reason = null;
        return true;
    }

    public bool Start()
    {
        if (_isDisposed) return false;
        if (IsActive) return true;

        LastErrorReason = null;

        if (!IsSupportedEnvironment(out var envReason))
        {
            LastErrorReason = envReason;
            Logger.Warn($"[NativeTaskbar] Unsupported environment: {envReason}");
            return false;
        }

        string dllPath = Path.Combine(AppContext.BaseDirectory, DllFileName);
        if (!File.Exists(dllPath))
        {
            LastErrorReason = $"{DllFileName} not found.";
            Logger.Warn($"[NativeTaskbar] {LastErrorReason}");
            return false;
        }

        if (!IsValidPeX64(dllPath))
        {
            LastErrorReason = $"{DllFileName} failed x64 PE integrity check.";
            Logger.Error($"[NativeTaskbar] {LastErrorReason}");
            return false;
        }

        IntPtr trayHwnd = FindWindow("Shell_TrayWnd", null);
        if (trayHwnd == IntPtr.Zero)
        {
            LastErrorReason = "Shell_TrayWnd not found.";
            Logger.Warn($"[NativeTaskbar] {LastErrorReason}");
            return false;
        }

        uint explorerThreadId = GetWindowThreadProcessId(trayHwnd, out uint explorerPid);
        if (explorerThreadId == 0 || explorerPid == 0)
        {
            LastErrorReason = "Failed to resolve Explorer UI thread.";
            Logger.Warn($"[NativeTaskbar] {LastErrorReason}");
            return false;
        }

        try
        {
            using var explorerProc = Process.GetProcessById((int)explorerPid);
            if (!string.Equals(explorerProc.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase))
            {
                LastErrorReason = $"Unexpected shell process: {explorerProc.ProcessName}.";
                Logger.Warn($"[NativeTaskbar] {LastErrorReason}");
                return false;
            }
        }
        catch (Exception ex)
        {
            LastErrorReason = $"Failed to verify explorer.exe process: {ex.Message}";
            Logger.Warn(ex, "[NativeTaskbar] Failed to verify explorer.exe process.");
            return false;
        }

        try
        {
            _nativeModule = LoadLibrary(dllPath);
            if (_nativeModule == IntPtr.Zero)
            {
                LastErrorReason = $"LoadLibrary failed (Win32 {Marshal.GetLastWin32Error()}).";
                Logger.Error($"[NativeTaskbar] {LastErrorReason}");
                Stop();
                return false;
            }

            IntPtr verPtr = GetProcAddress(_nativeModule, "FFNT_GetContractVersion");
            IntPtr getMsgProcPtr = GetProcAddress(_nativeModule, "FFNT_GetMsgProc");
            IntPtr mouseProcPtr = GetProcAddress(_nativeModule, "FFNT_MouseProc");
            if (verPtr == IntPtr.Zero || getMsgProcPtr == IntPtr.Zero || mouseProcPtr == IntPtr.Zero)
            {
                LastErrorReason = "Missing required exports in native DLL.";
                Logger.Error($"[NativeTaskbar] {LastErrorReason}");
                Stop();
                return false;
            }

            var getVer = Marshal.GetDelegateForFunctionPointer<GetContractVersionDelegate>(verPtr);
            uint version = getVer();
            if (version != ContractVersion)
            {
                LastErrorReason = $"Contract version mismatch: expected {ContractVersion}, got {version}.";
                Logger.Error($"[NativeTaskbar] {LastErrorReason}");
                Stop();
                return false;
            }

            EnsureIpcWindow();

            string mapName = $"{SharedMemPrefix}{explorerPid}";
            _mmf = MemoryMappedFile.CreateOrOpen(mapName, Marshal.SizeOf<FfntSharedConfig>());
            _mmfView = _mmf.CreateViewAccessor(0, Marshal.SizeOf<FfntSharedConfig>());

            string shutdownEventName = $"{ShutdownEventPrefix}{explorerPid}";
            _shutdownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, shutdownEventName);
            _shutdownEvent.Reset();

            var cfg = new FfntSharedConfig
            {
                ContractVersion = ContractVersion,
                HostProcessId = (uint)Environment.ProcessId,
                IpcWindowHandle = (ulong)_ipcSource!.Handle.ToInt64(),
                Enabled = _middleClickEnabled ? 1 : 0,
                WheelEnabled = _wheelEnabled ? 1 : 0,
                FailOpen = 0,
                ShutdownRequested = 0,
                ActiveCallbacks = 0
            };
            _mmfView.Write(0, ref cfg);

            List<uint> targetThreadIds = GetExplorerTaskbarThreadIds(explorerPid, explorerThreadId);
            foreach (uint threadId in targetThreadIds)
            {
                IntPtr getMsgHook = SetWindowsHookEx(WhGetMessage, getMsgProcPtr, _nativeModule, threadId);
                IntPtr mouseHook = SetWindowsHookEx(WhMouse, mouseProcPtr, _nativeModule, threadId);
                if (getMsgHook == IntPtr.Zero || mouseHook == IntPtr.Zero)
                {
                    int win32Error = Marshal.GetLastWin32Error();
                    if (getMsgHook != IntPtr.Zero)
                    {
                        UnhookWindowsHookEx(getMsgHook);
                    }
                    if (mouseHook != IntPtr.Zero)
                    {
                        UnhookWindowsHookEx(mouseHook);
                    }
                    if (_hooks.Count == 0)
                    {
                        LastErrorReason = $"SetWindowsHookEx failed (Win32 {win32Error}).";
                        Logger.Error($"[NativeTaskbar] {LastErrorReason}");
                        Stop();
                        return false;
                    }

                    Logger.Warn($"[NativeTaskbar] Failed to attach hooks to secondary Explorer thread {threadId} (Win32 {win32Error}).");
                    continue;
                }

                _hooks.Add((getMsgHook, threadId));
                _hooks.Add((mouseHook, threadId));
            }

            Logger.Info($"[NativeTaskbar] Attached to explorer.exe PID {explorerPid}, threads [{string.Join(", ", _hooks.Select(h => h.ThreadId).Distinct())}].");
            return true;
        }
        catch (Exception ex)
        {
            LastErrorReason = ex.Message;
            Logger.Error(ex, "[NativeTaskbar] Failed to start native taskbar bridge.");
            Stop();
            return false;
        }
    }

    public void SetFeatureFlags(bool middleClickEnabled, bool wheelEnabled)
    {
        _middleClickEnabled = middleClickEnabled;
        _wheelEnabled = wheelEnabled;

        if (_mmfView == null)
        {
            return;
        }

        try
        {
            _mmfView.Read(0, out FfntSharedConfig cfg);
            cfg.Enabled = middleClickEnabled ? 1 : 0;
            cfg.WheelEnabled = wheelEnabled ? 1 : 0;
            _mmfView.Write(0, ref cfg);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "[NativeTaskbar] Error updating feature flags.");
        }
    }

    public void Stop()
    {
        if (_mmfView != null)
        {
            try
            {
                _mmfView.Read(0, out FfntSharedConfig cfg);
                cfg.FailOpen = 1;
                cfg.Enabled = 0;
                cfg.WheelEnabled = 0;
                cfg.ShutdownRequested = 1;
                _mmfView.Write(0, ref cfg);
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NativeTaskbar] Error updating shared config during stop.");
            }
        }

        foreach ((IntPtr hookHandle, uint _) in _hooks)
        {
            if (hookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hookHandle);
            }
        }

        foreach (uint threadId in _hooks.Select(h => h.ThreadId).Distinct())
        {
            if (threadId != 0)
            {
                NativeMethods.PostThreadMessage(threadId, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        _hooks.Clear();

        if (_mmfView != null)
        {
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 200)
                {
                    _mmfView.Read(0, out FfntSharedConfig cfg);
                    if (cfg.ActiveCallbacks <= 0)
                    {
                        break;
                    }
                    Thread.Sleep(5);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NativeTaskbar] Error waiting for active callbacks during stop.");
            }
        }

        if (_shutdownEvent != null)
        {
            try
            {
                _shutdownEvent.Set();
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NativeTaskbar] Error signaling shutdown event during stop.");
            }
            _shutdownEvent.Dispose();
            _shutdownEvent = null;
        }

        _mmfView?.Dispose();
        _mmfView = null;
        _mmf?.Dispose();
        _mmf = null;

        if (_nativeModule != IntPtr.Zero)
        {
            FreeLibrary(_nativeModule);
            _nativeModule = IntPtr.Zero;
        }

        _ipcSource?.Dispose();
        _ipcSource = null;
    }

    private static List<uint> GetExplorerTaskbarThreadIds(uint explorerPid, uint primaryThreadId)
    {
        List<uint> threadIds = [primaryThreadId];
        HashSet<uint> seen = [primaryThreadId];

        List<(IntPtr Hwnd, uint ThreadId)> taskbarWindows = ExplorerTaskbarHelper.GetVisibleTaskbarWindows(explorerPid);
        foreach ((IntPtr _, uint tid) in taskbarWindows)
        {
            if (seen.Add(tid))
            {
                threadIds.Add(tid);
            }
        }

        return threadIds;
    }

    private void EnsureIpcWindow()
    {
        if (_ipcSource != null) return;

        var parameters = new HwndSourceParameters("FluentFlyoutNativeTaskbarIpc")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _ipcSource = new HwndSource(parameters);
        _ipcSource.AddHook(IpcWndProc);
    }

    private IntPtr IpcWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmFfntQueryMiddleDown)
        {
            handled = true;
            Point pt = UnpackPoint(wParam);
            int clickId = unchecked((int)lParam.ToInt64());
            try
            {
                bool res = _onQueryMiddleDown(pt, clickId);
                return res ? new IntPtr(ResultIntercept) : new IntPtr(ResultPassThrough);
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NativeTaskbar] Error handling middle-down query.");
                return new IntPtr(ResultPassThrough);
            }
        }

        if (msg == WmFfntExecMiddleUp)
        {
            handled = true;
            int clickId = unchecked((int)lParam.ToInt64());
            try
            {
                _onExecMiddleUp(clickId);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[NativeTaskbar] Error executing middle-up action.");
            }
            return IntPtr.Zero;
        }

        if (msg == WmFfntQueryWheel)
        {
            handled = true;
            Point pt = UnpackPoint(wParam);
            int delta = unchecked((short)(lParam.ToInt64() & 0xFFFF));
            bool intercept = false;
            try
            {
                intercept = _onQueryWheel?.Invoke(pt, delta) ?? false;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[NativeTaskbar] Error querying wheel target.");
            }
            return new IntPtr(intercept ? ResultIntercept : ResultPassThrough);
        }

        if (msg == WmFfntHoverHint)
        {
            handled = true;
            Point pt = UnpackPoint(wParam);
            try
            {
                _onHoverHint?.Invoke(pt);
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "[NativeTaskbar] Error handling taskbar hover hint.");
            }
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private static Point UnpackPoint(IntPtr packed)
    {
        int raw = unchecked((int)packed.ToInt64());
        short x = unchecked((short)(raw & 0xFFFF));
        short y = unchecked((short)((raw >> 16) & 0xFFFF));
        return new Point(x, y);
    }

    internal static bool IsValidPeX64(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);
            if (fs.Length < 64) return false;
            if (br.ReadUInt16() != 0x5A4D) return false; // MZ
            fs.Seek(0x3C, SeekOrigin.Begin);
            int peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 6 > fs.Length) return false;
            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) return false; // PE\0\0
            ushort machine = br.ReadUInt16();
            return machine == 0x8664; // IMAGE_FILE_MACHINE_AMD64
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "[NativeTaskbar] Error validating x64 PE header.");
            return false;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Stop();
    }
}
