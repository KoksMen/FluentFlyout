// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes.Utils;
using FluentFlyoutWPF.Models;
using FluentFlyoutWPF.ViewModels;
using FluentFlyoutWPF.Windows;
using NLog;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyoutWPF.Classes.Services;

public sealed partial class TaskbarAppVolumeService : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const int SnapshotRefreshIdle = 0;
    private const int SnapshotRefreshRunning = 1;
    private const int SnapshotRefreshRerun = 2;
    private const int MiddleClickExpiryMs = 5000;

    private readonly record struct PendingMiddleClick(string AppName, Rect Bounds, IntPtr TaskbarHwnd, long QueryTick);
    private readonly record struct TaskbarButtonEntry(string AppName, Rect Bounds);
    private sealed record TaskbarSnapshot(IntPtr TaskbarHwnd, IReadOnlyList<TaskbarButtonEntry> Buttons, Rect VolumeIconRect, long CapturedTick);
    private sealed record CachedVolumeIconBounds(Rect Bounds, DateTime CapturedUtc);

    private readonly MainWindow _mainWindow;
    private readonly LowLevelMouseProc _mouseProc;
    private IntPtr _hookId = IntPtr.Zero;
    private NativeTaskbarBridge? _nativeBridge;
    private readonly ConcurrentDictionary<int, PendingMiddleClick> _pendingMiddleClicks = new();
    private readonly ConcurrentDictionary<IntPtr, TaskbarSnapshot> _snapshots = new();
    private readonly ConcurrentDictionary<IntPtr, byte> _dirtyTaskbars = new();
    private volatile CachedVolumeIconBounds? _cachedVolumeIcon;
    private int _snapshotRefreshState = SnapshotRefreshIdle;
    private WinEventProc? _winEventProc;
    private IntPtr _explorerWinEventHook;
    private uint _hookedExplorerPid;
    private long _lastWinEventScheduleTick;
    private long _lastHoverHintResolveTick;
    private int _trailingRefreshScheduled;
    private ExplorerTaskbarInfo _cachedExplorerInfo;
    private bool _isDisposed;

    // Cache to avoid querying UI Automation repeatedly on every mouse wheel tick
    private Rect _cachedBounds = Rect.Empty;
    private string? _cachedAppName;
    private AudioSessionModel? _cachedSession;
    private long _lastHoverTick;
    private bool _cachedSessionResolved;
    private int _pendingAppScrollDelta;
    private int _appScrollDispatchPending;
    private POINT _pendingAppScrollPoint;
    private IntPtr _pendingAppScrollTaskbarHwnd;
    private float _appScrollAccumulator;
    private int _pendingMasterWheelDelta;
    private int _masterWheelDispatchPending;

    private static readonly HashSet<string> SystemTaskbarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Start", "Пуск",
        "Search", "Поиск",
        "Task View", "Представление задач",
        "Widgets", "Мини-приложения",
        "Copilot",
        "System tray", "Область уведомлений",
        "Notification Chevron",
        "Show hidden icons", "Отображать скрытые значки",
        "Clock", "Часы",
        "Action center", "Центр уведомлений",
        "Show desktop", "Свернуть все окна",
        "Running applications", "Приложения на панели задач",
        "Taskbar", "Панель задач",
        "ReBarWindow32", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "XamlExplorerHostIslandWindow", "DesktopWindowTarget"
    };

    private static readonly Dictionary<string, string[]> AppProcessAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        { "Yandex", new[] { "browser", "yandex" } },
        { "Яндекс", new[] { "browser", "yandex" } },
        { "Chrome", new[] { "chrome" } },
        { "Google Chrome", new[] { "chrome" } },
        { "Edge", new[] { "msedge" } },
        { "Microsoft Edge", new[] { "msedge" } },
        { "Firefox", new[] { "firefox" } },
        { "Mozilla Firefox", new[] { "firefox" } },
        { "Opera", new[] { "opera", "opera_gx" } },
        { "Discord", new[] { "discord" } },
        { "Telegram", new[] { "telegram" } },
        { "Telegram Desktop", new[] { "telegram" } },
        { "Spotify", new[] { "spotify" } },
        { "Steam", new[] { "steam", "steamwebhelper" } },
    };

    public TaskbarAppVolumeService(MainWindow mainWindow)
    {
        _mainWindow = mainWindow;
        _mouseProc = HookCallback;
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero) return;

        try
        {
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            if (curModule != null)
            {
                _hookId = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(curModule.ModuleName), 0);
                if (_hookId == IntPtr.Zero)
                {
                    Logger.Warn("Failed to install taskbar mouse hook.");
                }
                else
                {
                    Logger.Info("Taskbar app volume mouse hook installed successfully.");
                    StartSnapshotTracking();
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Exception installing taskbar mouse hook");
        }
    }

    public void Stop()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
            Logger.Info("Taskbar app volume mouse hook uninstalled.");
        }

        StopNativeMiddleClickMute();
        StopSnapshotTrackingIfIdle();
        Interlocked.Exchange(ref _appScrollDispatchPending, 0);
        Interlocked.Exchange(ref _pendingAppScrollDelta, 0);
        Interlocked.Exchange(ref _masterWheelDispatchPending, 0);
        Interlocked.Exchange(ref _pendingMasterWheelDelta, 0);
    }

    public bool StartNativeMiddleClickMute()
    {
        if (_isDisposed) return false;
        if (NativeTaskbarBridge.IsSafeModeRequested())
        {
            Logger.Info("[TaskbarAppVolume] Safe mode active (--safe-mode); skipping native DLL load.");
            return false;
        }

        _nativeBridge ??= new NativeTaskbarBridge(OnQueryMiddleDown, OnExecMiddleUp, OnQueryWheel, OnHoverHint);
        _nativeBridge.SetFeatureFlags(
            SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled,
            SettingsManager.Current.TaskbarVolumeIconScrollEnabled);
        if (_nativeBridge.IsActive)
        {
            StartSnapshotTracking();
            return true;
        }

        SettingsManager.Current.NativeSessionInProgress = true;
        SettingsManager.SaveSettings();

        bool started = _nativeBridge.Start();
        if (!started)
        {
            SettingsManager.Current.NativeSessionInProgress = false;
            SettingsManager.Current.NativeConsecutiveFailures++;
            SettingsManager.SaveSettings();
            Logger.Warn($"[TaskbarAppVolume] Native middle-click mute failed to start: {_nativeBridge.LastErrorReason}");
        }
        else
        {
            if (SettingsManager.Current.NativeConsecutiveFailures != 0)
            {
                SettingsManager.Current.NativeConsecutiveFailures = 0;
                SettingsManager.SaveSettings();
            }
            StartSnapshotTracking();
        }
        return started;
    }

    public void StopNativeMiddleClickMute(bool isCleanShutdown = true)
    {
        _pendingMiddleClicks.Clear();
        _nativeBridge?.Stop();
        StopSnapshotTrackingIfIdle(force: !isCleanShutdown);

        if (isCleanShutdown)
        {
            bool changed = SettingsManager.Current.NativeSessionInProgress ||
                           SettingsManager.Current.NativeConsecutiveFailures != 0;
            SettingsManager.Current.NativeSessionInProgress = false;
            SettingsManager.Current.NativeConsecutiveFailures = 0;
            if (changed)
            {
                SettingsManager.SaveSettings();
            }
        }
    }

    public void SyncNativeFeatures()
    {
        bool middleClick = SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled;
        bool wheel = SettingsManager.Current.TaskbarVolumeIconScrollEnabled;

        if (!middleClick && !wheel)
        {
            StopNativeMiddleClickMute();
            return;
        }

        if (_nativeBridge?.IsActive == true)
        {
            _nativeBridge.SetFeatureFlags(middleClick, wheel);
        }
        else
        {
            StartNativeMiddleClickMute();
        }
    }

    public void HandleStartupNativeMiddleClickMute()
    {
        if (_isDisposed || (!SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled && !SettingsManager.Current.TaskbarVolumeIconScrollEnabled))
        {
            return;
        }

        if (NativeTaskbarBridge.IsSafeModeRequested())
        {
            Logger.Info("[TaskbarAppVolume] Safe mode active (--safe-mode); skipping native taskbar integration.");
            return;
        }

        if (SettingsManager.Current.NativeSessionInProgress)
        {
            SettingsManager.Current.NativeSessionInProgress = false;
            SettingsManager.Current.NativeConsecutiveFailures++;
            SettingsManager.SaveSettings();

            if (!TryRecoverAfterFailure(showForcedDisabledDialog: true))
            {
                return;
            }
        }

        if (!StartNativeMiddleClickMute())
        {
            SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled = false;
            SettingsManager.Current.TaskbarVolumeIconScrollEnabled = false;
            SettingsManager.SaveSettings();
        }
    }

    public void HandleExplorerRestart()
    {
        if (_isDisposed || (!SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled && !SettingsManager.Current.TaskbarVolumeIconScrollEnabled))
        {
            return;
        }

        if (NativeTaskbarBridge.IsSafeModeRequested())
        {
            Logger.Info("[TaskbarAppVolume] Explorer restarted in safe mode; native DLL remains unloaded.");
            return;
        }

        // Clean up stale hook/MMF from the previous Explorer process without resetting failure count
        StopNativeMiddleClickMute(isCleanShutdown: false);
        _cachedExplorerInfo = default;
        _snapshots.Clear();

        SettingsManager.Current.NativeSessionInProgress = false;
        SettingsManager.Current.NativeConsecutiveFailures++;
        SettingsManager.SaveSettings();

        if (!TryRecoverAfterFailure(showForcedDisabledDialog: true))
        {
            return;
        }

        if (!StartNativeMiddleClickMute())
        {
            SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled = false;
            SettingsManager.SaveSettings();
        }
    }

    private static bool TryRecoverAfterFailure(bool showForcedDisabledDialog)
    {
        if (SettingsManager.Current.NativeConsecutiveFailures >= 2)
        {
            SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled = false;
            SettingsManager.SaveSettings();
            if (showForcedDisabledDialog)
            {
                System.Windows.MessageBox.Show(
                    (string)System.Windows.Application.Current.FindResource("NativeRecoveryForcedDisabledMessage"),
                    (string)System.Windows.Application.Current.FindResource("NativeRecoveryDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            return false;
        }

        if (SettingsManager.Current.NativeRecoveryBehavior == 1)
        {
            // Always keep disabled after restart/crash
            SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled = false;
            SettingsManager.SaveSettings();
            return false;
        }

        if (SettingsManager.Current.NativeRecoveryBehavior == 0)
        {
            var result = System.Windows.MessageBox.Show(
                (string)System.Windows.Application.Current.FindResource("NativeRecoveryAskMessage"),
                (string)System.Windows.Application.Current.FindResource("NativeRecoveryDialogTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled = false;
                SettingsManager.SaveSettings();
                return false;
            }
        }

        return true;
    }

    public string? NativeBridgeLastError => _nativeBridge?.LastErrorReason;

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)WM_MOUSEWHEEL && SettingsManager.Current.TaskbarAppVolumeScrollEnabled)
        {
            MSLLHOOKSTRUCT hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            short delta = (short)((hookStruct.mouseData >> 16) & 0xffff);
            if (HandleTaskbarScroll(hookStruct.pt, delta))
            {
                // Swallowed: prevent Windows default scroll behavior
                return (IntPtr)1;
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private bool HandleTaskbarScroll(POINT pt, short delta)
    {
        try
        {
            if (!TryGetTaskbarTargetAtPoint(pt, allowFloatingThumbnails: true, out IntPtr taskbarHwnd, out IntPtr floatingThumbnailHwnd))
            {
                return false;
            }

            if (floatingThumbnailHwnd == IntPtr.Zero && IsSystemTrayScrollTarget(pt, taskbarHwnd))
            {
                // Let Explorer's WH_GETMESSAGE hook (FFNT_GetMsgProc -> OnQueryWheel) handle system volume icon scroll
                return false;
            }

            if (floatingThumbnailHwnd != IntPtr.Zero)
            {
                ShowWindow(floatingThumbnailHwnd, SW_HIDE);
                if (GetWindowRect(taskbarHwnd, out RECT taskbarRect))
                {
                    pt.Y = taskbarRect.Top + ((taskbarRect.Bottom - taskbarRect.Top) / 2);
                }
            }

            _pendingAppScrollPoint = pt;
            _pendingAppScrollTaskbarHwnd = taskbarHwnd;
            Interlocked.Add(ref _pendingAppScrollDelta, delta);

            if (Interlocked.CompareExchange(ref _appScrollDispatchPending, 1, 0) == 0)
            {
                _mainWindow.Dispatcher.BeginInvoke(ProcessPendingTaskbarScroll, DispatcherPriority.Input);
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Error handling taskbar scroll hit-test");
            return false;
        }
    }

    private void ProcessPendingTaskbarScroll()
    {
        Interlocked.Exchange(ref _appScrollDispatchPending, 0);
        int delta = Interlocked.Exchange(ref _pendingAppScrollDelta, 0);
        if (_isDisposed || delta == 0 || !SettingsManager.Current.TaskbarAppVolumeScrollEnabled)
        {
            return;
        }

        ProcessTaskbarScroll(_pendingAppScrollPoint, delta, _pendingAppScrollTaskbarHwnd);
    }

    private void ProcessTaskbarScroll(POINT pt, int delta, IntPtr taskbarHwnd)
    {
        VolumeMixerWindow? mixer = _mainWindow.VolumeMixerWindow;
        if (mixer == null)
        {
            return;
        }

        Point point = new(pt.X, pt.Y);
        long now = Environment.TickCount64;

        // 1. Check if point is inside cached taskbar button (only for single button sized bounds)
        bool isButtonSized = _cachedBounds.Width > 0 && _cachedBounds.Width <= 240 && _cachedBounds.Height > 0 && _cachedBounds.Height <= 80;
        bool useCache = _cachedBounds != Rect.Empty
                        && isButtonSized
                        && _cachedBounds.Contains(point)
                        && (now - _lastHoverTick) < 1000;

        Rect anchorRect = _cachedBounds;
        string? appName = _cachedAppName;
        AudioSessionModel? session = _cachedSession;

        if (useCache)
        {
            _lastHoverTick = now;
        }
        else
        {
            bool matchedSnapshot = TryFindSnapshotButton(taskbarHwnd, point, out appName, out anchorRect);
            if (!matchedSnapshot)
            {
                (appName, anchorRect) = ResolveTaskbarElement(point);
                RequestSnapshotRefresh(taskbarHwnd);
            }
            bool newIsButtonSized = anchorRect.Width > 0 && anchorRect.Width <= 240 && anchorRect.Height > 0 && anchorRect.Height <= 80;
            _cachedBounds = newIsButtonSized ? anchorRect : Rect.Empty;
            if (!string.Equals(_cachedAppName, appName, StringComparison.OrdinalIgnoreCase))
            {
                _appScrollAccumulator = 0f;
            }
            _cachedAppName = appName;
            _lastHoverTick = now;
            session = null;
            _cachedSession = null;
            _cachedSessionResolved = false;
            Logger.Debug($"[TaskbarAppVolume] Fresh resolution at ({pt.X},{pt.Y}): appName='{appName}', anchorRect={anchorRect}, snapshot={matchedSnapshot}");
        }

        float stepFraction = Math.Clamp(SettingsManager.Current.VolumeScrollStep, 1, 20) / 100.0f;
        _appScrollAccumulator += (delta / 120.0f) * stepFraction;
        if (MathF.Abs(_appScrollAccumulator) < 0.005f)
        {
            return;
        }

        float step = _appScrollAccumulator;
        _appScrollAccumulator = 0f;

        if (!string.IsNullOrEmpty(appName) && session == null && !_cachedSessionResolved)
        {
            session = ResolveSession(appName, mixer.ViewModel, allowRefresh: false);
            _cachedSession = session;
            _cachedSessionResolved = true;
        }

        if (session != null)
        {
            Logger.Debug($"[TaskbarAppVolume] Adjusting per-app volume for '{session.DisplayName}' (PID {session.ProcessId}) by {step}");
            session.AdjustVolume(step);
            mixer.ViewModel.UpdateActiveAppVolumeDisplay(session);

            if (anchorRect != Rect.Empty)
            {
                MainWindow.DismissTaskbarThumbnails(anchorRect, taskbarHwnd);
            }

            if (!mixer.IsTaskbarAnchored && !mixer.ViewModel.IsExpanded)
            {
                mixer.ShowAppFlyout(session, anchorRect != Rect.Empty ? anchorRect : null, isTaskbarApp: true);
            }
        }
        else
        {
            Logger.Debug($"[TaskbarAppVolume] No app session found for appName='{appName}', skipping volume adjustment.");
        }
    }

    private static string? TryNormalizeTaskbarName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName) || SystemTaskbarNames.Contains(rawName))
        {
            return null;
        }

        string cleaned = CleanTaskbarAppName(rawName);
        return !string.IsNullOrWhiteSpace(cleaned) && !SystemTaskbarNames.Contains(cleaned)
            ? cleaned
            : null;
    }

    private static string? TryExtractTaskbarAppName(string? name, string? autoId, string? helpText)
    {
        string? normalizedName = TryNormalizeTaskbarName(name);
        if (normalizedName != null)
        {
            return normalizedName;
        }

        if (!string.IsNullOrWhiteSpace(autoId)
            && !autoId.StartsWith("Taskbar", StringComparison.OrdinalIgnoreCase)
            && !SystemTaskbarNames.Contains(autoId))
        {
            string cleanedId = CleanAutomationId(autoId);
            if (!string.IsNullOrWhiteSpace(cleanedId) && !SystemTaskbarNames.Contains(cleanedId))
            {
                return cleanedId;
            }
        }

        return TryNormalizeTaskbarName(helpText);
    }

    private static (string? appName, Rect bounds) ResolveTaskbarElement(System.Windows.Point point)
    {
        try
        {
            AutomationElement? element = AutomationElement.FromPoint(point);
            if (element != null)
            {
                AutomationElement? current = element;
                for (int i = 0; i < 12 && current != null; i++)
                {
                    try
                    {
                        string? extracted = TryExtractTaskbarAppName(current.Current.Name, current.Current.AutomationId, current.Current.HelpText);
                        if (!string.IsNullOrWhiteSpace(extracted))
                        {
                            Rect bounds = current.Current.BoundingRectangle;
                            Logger.Info($"[TaskbarAppVolume] Found at raw level {i}: '{extracted}', bounds: {bounds}");
                            return (extracted, bounds);
                        }

                        current = TreeWalker.RawViewWalker.GetParent(current);
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "FromPoint resolution failed");
        }

        return (null, Rect.Empty);
    }

    public static string CleanTaskbarAppName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;

        // Replace all non-breaking and special spaces with standard space
        string cleaned = Regex.Replace(rawName, @"[\u00A0\u1680\u2000-\u200B\u202F\u205F\u3000]", " ").Trim();

        // 1. Remove prefixes like "Приложение ", "App "
        cleaned = Regex.Replace(cleaned, @"^(?:Приложение|App)\s+", "", RegexOptions.IgnoreCase);

        // 2. Remove " (не отвечает)" / " (not responding)"
        cleaned = Regex.Replace(cleaned, @"\s*\((?:не отвечает|not responding)\)", "", RegexOptions.IgnoreCase);

        // 3. Remove pinned status: "закреплено", "pinned"
        cleaned = Regex.Replace(cleaned, @"\s*[,–—\-]?\s*(?:закреплено|закреплен[а-я]*|pinned)\s*$", "", RegexOptions.IgnoreCase);

        // 4. Remove window count suffixes:
        // e.g. " —1 запущенное окно", " - 1 running window", " — запущенных окон: 2", " - 2 running windows"
        cleaned = Regex.Replace(cleaned, @"\s*[-–—]\s*(?:запущенн\w+|открыт\w+|running)?\s*(?:окон|ок\w*|windows?)?[:\s]*\d+\s*(?:запущенн\w+|открыт\w+|running)?\s*(?:ок\w*|windows?)?", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s*[-–—]\s*\d+\s*(?:запущенн\w*|открыт\w*|running)?\s*(?:windows?|ок\w*)?", "", RegexOptions.IgnoreCase);

        // 5. Remove trailing pinned if left over
        cleaned = Regex.Replace(cleaned, @"\s*[,–—\-]?\s*(?:закреплено|закреплен[а-я]*|pinned)\s*$", "", RegexOptions.IgnoreCase);

        // 6. Remove badges like "(12)" at the end: e.g. "Telegram (12)" -> "Telegram"
        cleaned = Regex.Replace(cleaned, @"\s*\(\d+\)$", "");

        // 7. Safety fallback: if there is still a dash like " — ", take the left side
        int dashIdx = cleaned.IndexOfAny(new[] { '—', '–' });
        if (dashIdx > 0)
        {
            cleaned = cleaned.Substring(0, dashIdx).Trim();
        }

        return cleaned.Trim();
    }

    public static string CleanAutomationId(string autoId)
    {
        if (string.IsNullOrWhiteSpace(autoId)) return string.Empty;

        string trimmed = autoId.Trim();

        if (trimmed.Contains('\\') || trimmed.Contains('/'))
        {
            try
            {
                string fn = System.IO.Path.GetFileNameWithoutExtension(trimmed);
                if (!string.IsNullOrWhiteSpace(fn)) return fn;
            }
            catch { }
        }

        if (trimmed.StartsWith("App_AppUserModelId_", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed.Substring("App_AppUserModelId_".Length);
            int dot = rest.LastIndexOf('.');
            if (dot >= 0 && dot < rest.Length - 1)
            {
                rest = rest.Substring(dot + 1);
            }
            return rest;
        }

        return trimmed;
    }

    private void StartSnapshotTracking()
    {
        if (_isDisposed)
        {
            return;
        }

        if (_winEventProc == null)
        {
            _winEventProc = OnSnapshotWinEvent;
        }

        if (ExplorerTaskbarHelper.TryGetPrimaryTaskbarInfo(ref _cachedExplorerInfo, out ExplorerTaskbarInfo explorerInfo))
        {
            if (_explorerWinEventHook != IntPtr.Zero && _hookedExplorerPid != explorerInfo.ExplorerPid)
            {
                UnhookWinEvent(_explorerWinEventHook);
                _explorerWinEventHook = IntPtr.Zero;
                _hookedExplorerPid = 0;
            }

            if (_explorerWinEventHook == IntPtr.Zero)
            {
                _explorerWinEventHook = SetWinEventHook(
                    EVENT_OBJECT_CREATE,
                    EVENT_OBJECT_REORDER,
                    IntPtr.Zero,
                    _winEventProc,
                    explorerInfo.ExplorerPid,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
                if (_explorerWinEventHook != IntPtr.Zero)
                {
                    _hookedExplorerPid = explorerInfo.ExplorerPid;
                }
            }
        }

        RequestAllTaskbarsSnapshotRefresh();
    }

    private void StopSnapshotTrackingIfIdle(bool force = false)
    {
        if (!force && (_hookId != IntPtr.Zero || _nativeBridge?.IsActive == true))
        {
            return;
        }

        if (_explorerWinEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_explorerWinEventHook);
            _explorerWinEventHook = IntPtr.Zero;
            _hookedExplorerPid = 0;
        }

        Interlocked.Exchange(ref _trailingRefreshScheduled, 0);
        _dirtyTaskbars.Clear();
        _snapshots.Clear();
    }

    private void OnSnapshotWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_isDisposed || hwnd == IntPtr.Zero || (idObject != 0 && idObject != OBJID_CLIENT))
        {
            return;
        }

        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero)
        {
            root = hwnd;
        }

        string rootClass = ExplorerTaskbarHelper.GetWindowClassName(root);
        if (!ExplorerTaskbarHelper.IsTaskbarWindowClass(rootClass) && rootClass != "XamlExplorerHostIslandWindow")
        {
            return;
        }

        long now = Environment.TickCount64;
        if ((now - _lastWinEventScheduleTick) < 150)
        {
            if (Interlocked.CompareExchange(ref _trailingRefreshScheduled, 1, 0) == 0)
            {
                _ = Task.Delay(180).ContinueWith(_ =>
                {
                    Interlocked.Exchange(ref _trailingRefreshScheduled, 0);
                    if (_isDisposed)
                    {
                        return;
                    }

                    _lastWinEventScheduleTick = Environment.TickCount64;
                    RequestAllTaskbarsSnapshotRefresh();
                }, TaskScheduler.Default);
            }
            return;
        }

        _lastWinEventScheduleTick = now;
        RequestAllTaskbarsSnapshotRefresh();
    }

    private void RequestAllTaskbarsSnapshotRefresh()
    {
        if (_isDisposed || !ExplorerTaskbarHelper.TryGetPrimaryTaskbarInfo(ref _cachedExplorerInfo, out ExplorerTaskbarInfo explorerInfo))
        {
            return;
        }

        List<(IntPtr Hwnd, uint ThreadId)> taskbars = ExplorerTaskbarHelper.GetVisibleTaskbarWindows(explorerInfo.ExplorerPid);
        if (taskbars.Count == 0 && explorerInfo.MainTrayHwnd != IntPtr.Zero)
        {
            RequestSnapshotRefresh(explorerInfo.MainTrayHwnd);
            return;
        }

        foreach ((IntPtr hwnd, uint _) in taskbars)
        {
            RequestSnapshotRefresh(hwnd);
        }
    }

    private void RequestSnapshotRefresh(IntPtr taskbarHwnd)
    {
        if (_isDisposed || taskbarHwnd == IntPtr.Zero)
        {
            return;
        }

        _dirtyTaskbars[taskbarHwnd] = 1;
        int prevState = Interlocked.CompareExchange(ref _snapshotRefreshState, SnapshotRefreshRunning, SnapshotRefreshIdle);
        if (prevState == SnapshotRefreshIdle)
        {
            _ = Task.Run(ProcessSnapshotRefreshLoop);
        }
        else if (prevState == SnapshotRefreshRunning)
        {
            Interlocked.CompareExchange(ref _snapshotRefreshState, SnapshotRefreshRerun, SnapshotRefreshRunning);
        }
    }

    private void ProcessSnapshotRefreshLoop()
    {
        try
        {
            while (!_isDisposed)
            {
                List<IntPtr> targets = [.. _dirtyTaskbars.Keys];
                foreach (IntPtr target in targets)
                {
                    _dirtyTaskbars.TryRemove(target, out _);
                    if (_isDisposed)
                    {
                        break;
                    }

                    TaskbarSnapshot? captured = CaptureTaskbarSnapshot(target);
                    if (captured != null)
                    {
                        _snapshots[target] = captured;
                        if (captured.VolumeIconRect != Rect.Empty)
                        {
                            _cachedVolumeIcon = new CachedVolumeIconBounds(captured.VolumeIconRect, DateTime.UtcNow);
                        }
                    }
                }

                if (!_dirtyTaskbars.IsEmpty)
                {
                    continue;
                }

                if (Interlocked.CompareExchange(ref _snapshotRefreshState, SnapshotRefreshIdle, SnapshotRefreshRunning) == SnapshotRefreshRunning)
                {
                    break;
                }

                Interlocked.Exchange(ref _snapshotRefreshState, SnapshotRefreshRunning);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "[TaskbarAppVolume] Snapshot refresh worker error.");
        }
        finally
        {
            Interlocked.Exchange(ref _snapshotRefreshState, SnapshotRefreshIdle);
        }
    }

    private static TaskbarSnapshot? CaptureTaskbarSnapshot(IntPtr taskbarHwnd)
    {
        if (taskbarHwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            AutomationElement? root = AutomationElement.FromHandle(taskbarHwnd);
            if (root == null)
            {
                return null;
            }

            CacheRequest cacheRequest = new()
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.None
            };
            cacheRequest.Add(AutomationElement.NameProperty);
            cacheRequest.Add(AutomationElement.AutomationIdProperty);
            cacheRequest.Add(AutomationElement.HelpTextProperty);
            cacheRequest.Add(AutomationElement.BoundingRectangleProperty);
            cacheRequest.Add(AutomationElement.ControlTypeProperty);

            List<TaskbarButtonEntry> buttons = [];
            Rect volumeIconRect = Rect.Empty;
            RECT trayNotifyRect = default;
            IntPtr trayNotifyHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
            bool hasTrayNotifyRect = trayNotifyHwnd != IntPtr.Zero
                && GetWindowRect(trayNotifyHwnd, out trayNotifyRect)
                && trayNotifyRect.Right > trayNotifyRect.Left;

            using (cacheRequest.Activate())
            {
                AutomationElementCollection found = root.FindAll(
                    TreeScope.Descendants,
                    new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Custom)));

                for (int i = 0; i < found.Count; i++)
                {
                    AutomationElement el = found[i];
                    try
                    {
                        Rect rect = el.Cached.BoundingRectangle;
                        if (rect.IsEmpty
                            || double.IsInfinity(rect.Left)
                            || double.IsInfinity(rect.Top)
                            || rect.Width <= 0
                            || rect.Height <= 0)
                        {
                            continue;
                        }

                        string name = el.Cached.Name ?? string.Empty;
                        string autoId = el.Cached.AutomationId ?? string.Empty;
                        string helpText = el.Cached.HelpText ?? string.Empty;

                        bool isTaskbarAppButton = autoId.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase);
                        bool isSystemVolumeId = autoId.Equals("Volume", StringComparison.OrdinalIgnoreCase)
                            || autoId.Equals("Audio", StringComparison.OrdinalIgnoreCase);
                        bool inTrayArea = !hasTrayNotifyRect || IsRectCenterInWin32Rect(rect, trayNotifyRect, margin: 8);

                        if (!isTaskbarAppButton
                            && rect.Width <= 240
                            && rect.Height <= 120
                            && (isSystemVolumeId || inTrayArea)
                            && TryMatchVolumeIconMetadata(autoId, name))
                        {
                            volumeIconRect = rect;
                            continue;
                        }

                        if (rect.Width > 320 || rect.Height > 140)
                        {
                            continue;
                        }

                        string? appName = TryExtractTaskbarAppName(name, autoId, helpText);
                        if (!string.IsNullOrWhiteSpace(appName))
                        {
                            buttons.Add(new TaskbarButtonEntry(appName, rect));
                        }
                    }
                    catch
                    {
                        // Ignore stale cached entry
                    }
                }
            }

            return new TaskbarSnapshot(taskbarHwnd, buttons, volumeIconRect, Environment.TickCount64);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "[TaskbarAppVolume] Failed to capture taskbar UIA snapshot.");
            return null;
        }
    }

    private bool TryFindSnapshotButton(IntPtr taskbarHwnd, Point screenPoint, out string? appName, out Rect bounds)
    {
        appName = null;
        bounds = Rect.Empty;

        if (!_snapshots.TryGetValue(taskbarHwnd, out TaskbarSnapshot? snapshot))
        {
            return false;
        }

        double bestArea = double.MaxValue;
        foreach (TaskbarButtonEntry entry in snapshot.Buttons)
        {
            if (entry.Bounds.Contains(screenPoint))
            {
                double area = entry.Bounds.Width * entry.Bounds.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    appName = entry.AppName;
                    bounds = entry.Bounds;
                }
            }
        }

        return !string.IsNullOrWhiteSpace(appName);
    }

    private void OnHoverHint(Point screenPoint)
    {
        if (!SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled && !SettingsManager.Current.TaskbarVolumeIconScrollEnabled)
        {
            return;
        }

        long now = Environment.TickCount64;
        if ((now - _lastHoverHintResolveTick) < 60)
        {
            return;
        }

        POINT pt = ToWin32Point(screenPoint);
        if (!TryGetTaskbarTargetAtPoint(pt, allowFloatingThumbnails: false, out IntPtr taskbarHwnd, out _))
        {
            return;
        }

        if (_snapshots.TryGetValue(taskbarHwnd, out TaskbarSnapshot? snap))
        {
            bool overKnownTarget = TryFindSnapshotButton(taskbarHwnd, screenPoint, out _, out _)
                || IsSnapshotVolumeIconPoint(snap, screenPoint);
            long age = now - snap.CapturedTick;
            if (overKnownTarget && age < 2000)
            {
                return;
            }
            if (!overKnownTarget && age < 50)
            {
                return;
            }
        }

        _lastHoverHintResolveTick = now;
        RequestSnapshotRefresh(taskbarHwnd);
    }

    private bool OnQueryMiddleDown(Point screenPoint, int clickId)
    {
        long now = Environment.TickCount64;
        PruneExpiredMiddleClicks(now);

        if (!SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled)
        {
            return false;
        }

        POINT pt = ToWin32Point(screenPoint);
        if (!TryGetTaskbarTargetAtPoint(pt, allowFloatingThumbnails: false, out IntPtr taskbarHwnd, out _))
        {
            return false;
        }

        VolumeMixerWindow? mixer = _mainWindow.VolumeMixerWindow;
        if (mixer == null)
        {
            return false;
        }

        if (!TryFindSnapshotButton(taskbarHwnd, screenPoint, out string? appName, out Rect anchorRect) || string.IsNullOrWhiteSpace(appName))
        {
            RequestSnapshotRefresh(taskbarHwnd);
            return false;
        }

        List<AudioSessionModel> sessions = ResolveAllMatchingSessions(appName, mixer.ViewModel, allowRefresh: false);
        if (sessions.Count == 0)
        {
            return false;
        }

        _pendingMiddleClicks[clickId] = new PendingMiddleClick(appName, anchorRect, taskbarHwnd, now);
        return true;
    }

    private void PruneExpiredMiddleClicks(long now)
    {
        foreach (KeyValuePair<int, PendingMiddleClick> kv in _pendingMiddleClicks)
        {
            if (IsMiddleClickExpired(now, kv.Value.QueryTick))
            {
                _pendingMiddleClicks.TryRemove(kv.Key, out _);
            }
        }
    }

    private static bool IsMiddleClickExpired(long now, long queryTick)
        => (now - queryTick) > MiddleClickExpiryMs;

    private static bool IsSnapshotVolumeIconPoint(TaskbarSnapshot? snapshot, Point screenPoint)
        => snapshot != null
            && snapshot.VolumeIconRect != Rect.Empty
            && snapshot.VolumeIconRect.Contains(screenPoint);

    private static bool IsRectCenterInWin32Rect(Rect rect, RECT bounds, int margin)
    {
        double centerX = rect.Left + (rect.Width / 2.0);
        double centerY = rect.Top + (rect.Height / 2.0);
        return centerX >= (bounds.Left - margin)
            && centerX <= (bounds.Right + margin)
            && centerY >= (bounds.Top - margin)
            && centerY <= (bounds.Bottom + margin);
    }

    private bool OnQueryWheel(Point screenPoint, int delta)
    {
        if (!SettingsManager.Current.TaskbarVolumeIconScrollEnabled || delta == 0)
        {
            return false;
        }

        POINT pt = ToWin32Point(screenPoint);
        if (!TryGetTaskbarTargetAtPoint(pt, allowFloatingThumbnails: false, out IntPtr taskbarHwnd, out _))
        {
            return false;
        }

        bool isVolumeIcon = (_snapshots.TryGetValue(taskbarHwnd, out TaskbarSnapshot? snap)
            && IsSnapshotVolumeIconPoint(snap, screenPoint))
            || IsCachedVolumeIconPoint(screenPoint);

        if (!isVolumeIcon)
        {
            RequestSnapshotRefresh(taskbarHwnd);
            return false;
        }

        Interlocked.Add(ref _pendingMasterWheelDelta, delta);
        if (Interlocked.CompareExchange(ref _masterWheelDispatchPending, 1, 0) == 0)
        {
            _mainWindow.Dispatcher.BeginInvoke(ProcessPendingMasterWheelScroll, DispatcherPriority.Input);
        }

        return true;
    }

    private void ProcessPendingMasterWheelScroll()
    {
        Interlocked.Exchange(ref _masterWheelDispatchPending, 0);
        int delta = Interlocked.Exchange(ref _pendingMasterWheelDelta, 0);
        if (_isDisposed || delta == 0 || !SettingsManager.Current.TaskbarVolumeIconScrollEnabled)
        {
            return;
        }

        Logger.Debug($"[TaskbarVolumeIconScroll] Adjusting master volume, delta={delta}.");
        _mainWindow.AdjustMasterVolumeFromWheel(delta);
    }

    private bool IsCachedVolumeIconPoint(Point screenPoint)
    {
        CachedVolumeIconBounds? cached = _cachedVolumeIcon;
        return cached != null
            && cached.Bounds != Rect.Empty
            && (DateTime.UtcNow - cached.CapturedUtc).TotalSeconds < 5
            && cached.Bounds.Contains(screenPoint);
    }

    private bool IsSystemTrayScrollTarget(POINT pt, IntPtr taskbarHwnd)
    {
        if (!SettingsManager.Current.TaskbarVolumeIconScrollEnabled || _nativeBridge?.IsActive != true)
        {
            return false;
        }

        if (IsCachedVolumeIconPoint(new(pt.X, pt.Y)))
        {
            return true;
        }

        IntPtr trayNotifyHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        return trayNotifyHwnd != IntPtr.Zero
            && GetWindowRect(trayNotifyHwnd, out RECT trayNotifyRect)
            && IsPointInRect(pt, trayNotifyRect);
    }

    private static POINT ToWin32Point(Point screenPoint)
        => new()
        {
            X = (int)Math.Round(screenPoint.X),
            Y = (int)Math.Round(screenPoint.Y)
        };

    private static bool IsPointInRect(POINT pt, RECT rect)
        => pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;

    private bool TryGetTaskbarTargetAtPoint(POINT pt, bool allowFloatingThumbnails, out IntPtr taskbarHwnd, out IntPtr floatingThumbnailHwnd)
    {
        taskbarHwnd = IntPtr.Zero;
        floatingThumbnailHwnd = IntPtr.Zero;

        try
        {
            IntPtr hWndAtPoint = WindowFromPoint(pt);
            if (hWndAtPoint == IntPtr.Zero)
            {
                return false;
            }

            // Don't intercept if mouse is over our own windows (e.g., TaskbarWindow, MainWindow, VolumeMixerWindow)
            GetWindowThreadProcessId(hWndAtPoint, out uint hitPid);
            if (hitPid == 0 || hitPid == (uint)Environment.ProcessId)
            {
                return false;
            }

            if (!ExplorerTaskbarHelper.TryGetPrimaryTaskbarInfo(ref _cachedExplorerInfo, out ExplorerTaskbarInfo explorerInfo)
                || hitPid != explorerInfo.ExplorerPid)
            {
                return false;
            }

            IntPtr root = GetAncestor(hWndAtPoint, GA_ROOT);
            if (root == IntPtr.Zero)
            {
                root = hWndAtPoint;
            }

            string rootClass = ExplorerTaskbarHelper.GetWindowClassName(root);
            if (ExplorerTaskbarHelper.IsTaskbarWindowClass(rootClass))
            {
                taskbarHwnd = root;
                return true;
            }

            bool isIsland = rootClass is "XamlExplorerHostIslandWindow";
            bool isThumbnail = rootClass is "TaskListThumbnailWnd";
            if (!isIsland && !(allowFloatingThumbnails && isThumbnail))
            {
                return false;
            }

            IntPtr refTray = ExplorerTaskbarHelper.FindTaskbarForMonitor(root, explorerInfo);
            if (refTray == IntPtr.Zero || !GetWindowRect(refTray, out RECT trayRect))
            {
                return false;
            }

            if (isIsland && IsPointInRect(pt, trayRect))
            {
                taskbarHwnd = refTray;
                return true;
            }

            if (!allowFloatingThumbnails
                || !GetWindowRect(root, out RECT rootRect)
                || !IsRectNearTaskbar(rootRect, trayRect))
            {
                return false;
            }

            taskbarHwnd = refTray;
            floatingThumbnailHwnd = root;
            return true;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Error checking taskbar target at point");
            return false;
        }
    }

    private static bool IsRectNearTaskbar(RECT rootRect, RECT trayRect)
    {
        bool isHorizontal = (trayRect.Right - trayRect.Left) >= (trayRect.Bottom - trayRect.Top);
        return isHorizontal
            ? IsAxisNearTaskbar(rootRect.Left, rootRect.Right, rootRect.Top, rootRect.Bottom, trayRect.Left, trayRect.Right, trayRect.Top, trayRect.Bottom)
            : IsAxisNearTaskbar(rootRect.Top, rootRect.Bottom, rootRect.Left, rootRect.Right, trayRect.Top, trayRect.Bottom, trayRect.Left, trayRect.Right);
    }

    private static bool IsAxisNearTaskbar(
        int rootPrimaryStart,
        int rootPrimaryEnd,
        int rootCrossStart,
        int rootCrossEnd,
        int trayPrimaryStart,
        int trayPrimaryEnd,
        int trayCrossStart,
        int trayCrossEnd)
    {
        bool overlapsPrimary = rootPrimaryEnd > trayPrimaryStart && rootPrimaryStart < trayPrimaryEnd;
        bool nearTrailingEdge = rootCrossEnd <= (trayCrossEnd + 15) && rootCrossStart >= (trayCrossStart - 600);
        bool nearLeadingEdge = rootCrossStart >= (trayCrossStart - 15) && rootCrossEnd <= (trayCrossEnd + 600);
        return overlapsPrimary && (nearTrailingEdge || nearLeadingEdge);
    }

    private static bool TryMatchVolumeIconMetadata(string? automationId, string? name)
    {
        string autoId = automationId ?? string.Empty;
        string displayName = name ?? string.Empty;

        if (autoId.Equals("Volume", StringComparison.OrdinalIgnoreCase)
            || autoId.Equals("Audio", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !ContainsAny(displayName, "clock", "часы", "time", "время", "date", "дата", "notification", "уведомления", "language", "язык", "keyboard", "раскладка")
            && ContainsAny(
                displayName,
                "volume", "speaker", "audio", "sound", "headphones", "muted",
                "громкость", "динамик", "звук", "аудио", "наушники", "без звука", "том");
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (string keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void OnExecMiddleUp(int clickId)
    {
        if (!SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled)
        {
            _pendingMiddleClicks.Clear();
            return;
        }

        long now = Environment.TickCount64;
        if (!_pendingMiddleClicks.TryRemove(clickId, out PendingMiddleClick matched)
            || IsMiddleClickExpired(now, matched.QueryTick)
            || string.IsNullOrWhiteSpace(matched.AppName))
        {
            return;
        }

        string appName = matched.AppName;
        Rect anchorRect = matched.Bounds;
        IntPtr taskbarHwnd = matched.TaskbarHwnd;

        VolumeMixerWindow? mixer = _mainWindow.VolumeMixerWindow;
        if (mixer == null)
        {
            return;
        }

        List<AudioSessionModel> sessions = ResolveAllMatchingSessions(appName, mixer.ViewModel, allowRefresh: false);
        if (sessions.Count == 0)
        {
            return;
        }

        // AM-5: If at least one session is unmuted, mute all; if all are muted, unmute all.
        bool targetMute = sessions.Any(s => !s.IsMuted);
        foreach (AudioSessionModel session in sessions)
        {
            session.IsMuted = targetMute;
        }

        AudioSessionModel primarySession = sessions[0];
        if (mixer.ViewModel.IsAppFlyoutActive && mixer.ViewModel.ActiveAppDisplayName == primarySession.DisplayName)
        {
            mixer.ViewModel.IsActiveAppMuted = targetMute;
            mixer.ViewModel.ActiveAppVolume = primarySession.Volume;
        }

        if (anchorRect != Rect.Empty && taskbarHwnd != IntPtr.Zero)
        {
            MainWindow.DismissTaskbarThumbnails(anchorRect, taskbarHwnd);
        }

        if (!mixer.IsTaskbarAnchored && !mixer.ViewModel.IsExpanded)
        {
            mixer.ShowAppFlyout(primarySession, anchorRect != Rect.Empty ? anchorRect : null, isTaskbarApp: true);
        }
    }

    private static List<AudioSessionModel> ResolveAllMatchingSessions(string appName, VolumeMixerViewModel viewModel, bool allowRefresh = true)
    {
        AudioSessionModel? primary = ResolveSession(appName, viewModel, allowRefresh);
        if (primary == null)
        {
            return [];
        }

        string clean = appName.Trim();
        List<AudioSessionModel> candidates = viewModel.Sessions
            .Where(s => s.ProcessId > 0 && !s.SessionControl.IsSystemSoundsSession)
            .ToList();

        List<AudioSessionModel> matched = candidates.Where(s =>
            s.ProcessId == primary.ProcessId
            || (!string.IsNullOrEmpty(primary.ProcessName) && s.ProcessName.Equals(primary.ProcessName, StringComparison.OrdinalIgnoreCase))
            || s.DisplayName.Equals(primary.DisplayName, StringComparison.OrdinalIgnoreCase)
            || s.AppName.Equals(clean, StringComparison.OrdinalIgnoreCase)
            || s.DisplayName.Equals(clean, StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        return matched.Count > 0 ? matched : [primary];
    }

    private static AudioSessionModel? ResolveSession(string appName, VolumeMixerViewModel viewModel, bool allowRefresh = true)
    {
        if (string.IsNullOrWhiteSpace(appName)) return null;

        if (allowRefresh)
        {
            Logger.Info($"[TaskbarAppVolume] Resolving session for '{appName}'. Current sessions count: {viewModel.Sessions.Count}");
            foreach (AudioSessionModel s in viewModel.Sessions)
            {
                Logger.Info($"[TaskbarAppVolume]   Session: DisplayName='{s.DisplayName}', AppName='{s.AppName}', ProcessName='{s.ProcessName}', WindowTitle='{s.WindowTitle}', PID={s.ProcessId}");
            }
        }
        else if (Logger.IsDebugEnabled)
        {
            Logger.Debug($"[TaskbarAppVolume] Resolving session (cached) for '{appName}'. Sessions={viewModel.Sessions.Count}");
        }

        AudioSessionModel? session = MatchSession(appName, viewModel.Sessions);
        if (session != null)
        {
            if (allowRefresh)
            {
                Logger.Info($"[TaskbarAppVolume] Matched session: '{session.DisplayName}' (PID {session.ProcessId})");
            }
            return session;
        }

        if (!allowRefresh)
        {
            Logger.Debug($"[TaskbarAppVolume] Session not in cached list for '{appName}', returning fast pass-through.");
            return null;
        }

        // Try refreshing sessions once if not found
        Logger.Info("[TaskbarAppVolume] Session not in current list, calling RefreshSessions...");
        viewModel.RefreshSessions();

        session = MatchSession(appName, viewModel.Sessions);
        if (session != null)
        {
            Logger.Info($"[TaskbarAppVolume] Matched session after refresh: '{session.DisplayName}' (PID {session.ProcessId})");
            return session;
        }

        Logger.Warn($"[TaskbarAppVolume] Could not match audio session for appName '{appName}'");
        return null;
    }

    private static AudioSessionModel? MatchSession(string appName, IEnumerable<AudioSessionModel> sessions)
    {
        var list = sessions.Where(s => s.ProcessId > 0 && !s.SessionControl.IsSystemSoundsSession).ToList();
        if (list.Count == 0) return null;

        string clean = appName.Trim();

        // 1. Exact match with DisplayName, AppName, ProductName, or ProcessName
        var match = list.FirstOrDefault(s =>
            s.DisplayName.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
            s.AppName.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(s.ProductName) && s.ProductName.Equals(clean, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(s.ProcessName) && s.ProcessName.Equals(clean, StringComparison.OrdinalIgnoreCase)));
        if (match != null) return match;

        // 2. Exact match with .exe
        match = list.FirstOrDefault(s =>
            !string.IsNullOrEmpty(s.ProcessName) && (s.ProcessName + ".exe").Equals(clean, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;

        // 3. Known aliases match (e.g. Yandex -> browser.exe, Chrome -> chrome.exe) - exact alias match only
        foreach (var kvp in AppProcessAliases)
        {
            if (clean.Equals(kvp.Key, StringComparison.OrdinalIgnoreCase))
            {
                match = list.FirstOrDefault(s => kvp.Value.Any(alias => s.ProcessName.Equals(alias, StringComparison.OrdinalIgnoreCase)));
                if (match != null) return match;
            }
        }

        // 4. Forward prefix match only (e.g. shortcut "Telegram" matches session "Telegram Desktop", "VLC" matches "VLC media player")
        // NEVER do reverse prefix match where clean starts with session name, to prevent matching unrelated shortcuts!
        match = list.FirstOrDefault(s =>
            s.DisplayName.StartsWith(clean + " ", StringComparison.OrdinalIgnoreCase) ||
            s.AppName.StartsWith(clean + " ", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(s.ProductName) && s.ProductName.StartsWith(clean + " ", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(s.ProcessName) && s.ProcessName.StartsWith(clean + " ", StringComparison.OrdinalIgnoreCase)));
        if (match != null) return match;

        // 5. WindowTitle forward prefix match
        match = list.FirstOrDefault(s =>
            !string.IsNullOrEmpty(s.WindowTitle) &&
            s.WindowTitle.StartsWith(clean + " ", StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;

        // NO TOKEN MATCHING: If not found, return null to avoid false matches on apps without sound!
        return null;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Stop();
        StopSnapshotTrackingIfIdle(force: true);
    }
}
