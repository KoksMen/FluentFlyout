// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

#include "FluentFlyout.NativeTaskbar.h"
#include <wchar.h>

namespace
{
    HMODULE g_hModule = nullptr;
    HANDLE g_hMapFile = nullptr;
    FfntSharedConfig* g_pConfig = nullptr;
    HANDLE g_hWatchdogThread = nullptr;
    DWORD g_watchdogThreadId = 0;
    HANDLE g_hShutdownEvent = nullptr;
    INIT_ONCE g_initOnce = INIT_ONCE_STATIC_INIT;

    // Per-gesture state across Explorer taskbar UI threads
    volatile LONG g_interceptedMiddleDown = 0;
    volatile LONG g_inMiddleQuery = 0;
    volatile LONG g_lastHoverHintTick = 0;
    volatile LONG g_middleClickSeq = 0;
    volatile LONG g_activeMiddleClickId = 0;

    void CleanupSharedState()
    {
        if (g_pConfig != nullptr)
        {
            UnmapViewOfFile(g_pConfig);
            g_pConfig = nullptr;
        }
        if (g_hMapFile != nullptr)
        {
            CloseHandle(g_hMapFile);
            g_hMapFile = nullptr;
        }
    }

    bool EnsureSharedConfigLoaded()
    {
        if (g_pConfig != nullptr)
        {
            return true;
        }

        wchar_t mapName[128] = {};
        swprintf_s(mapName, L"%ls%lu", FFNT_SHARED_MEM_PREFIX, GetCurrentProcessId());

        HANDLE hMap = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, mapName);
        if (hMap == nullptr)
        {
            return false;
        }

        auto* pCfg = static_cast<FfntSharedConfig*>(
            MapViewOfFile(hMap, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(FfntSharedConfig)));
        if (pCfg == nullptr)
        {
            CloseHandle(hMap);
            return false;
        }

        if (pCfg->contractVersion != FFNT_CONTRACT_VERSION)
        {
            UnmapViewOfFile(pCfg);
            CloseHandle(hMap);
            return false;
        }

        g_hMapFile = hMap;
        g_pConfig = pCfg;
        return true;
    }

    DWORD WINAPI WatchdogThreadProc(LPVOID)
    {
        if (!EnsureSharedConfigLoaded() || g_pConfig == nullptr)
        {
            return 0;
        }

        DWORD hostPid = g_pConfig->hostProcessId;
        if (hostPid == 0)
        {
            return 0;
        }

        HANDLE hHost = OpenProcess(SYNCHRONIZE, FALSE, hostPid);
        if (hHost == nullptr)
        {
            // Host already gone -> fail-open immediately
            InterlockedExchange(&g_pConfig->failOpen, 1);
            InterlockedExchange(&g_pConfig->enabled, 0);
            return 0;
        }

        HANDLE waitHandles[2] = { hHost, g_hShutdownEvent };
        DWORD count = g_hShutdownEvent != nullptr ? 2 : 1;
        WaitForMultipleObjects(count, waitHandles, FALSE, INFINITE);

        // Host exited or shutdown requested: enforce fail-open
        if (g_pConfig != nullptr)
        {
            InterlockedExchange(&g_pConfig->failOpen, 1);
            InterlockedExchange(&g_pConfig->enabled, 0);
            InterlockedExchange(&g_pConfig->shutdownRequested, 1);

            for (int i = 0; i < 40 && InterlockedCompareExchange(&g_pConfig->activeCallbacks, 0, 0) > 0; ++i)
            {
                Sleep(5);
            }
        }

        CleanupSharedState();
        CloseHandle(hHost);

        if (g_hShutdownEvent != nullptr)
        {
            CloseHandle(g_hShutdownEvent);
            g_hShutdownEvent = nullptr;
        }

        if (g_hModule != nullptr)
        {
            FreeLibraryAndExitThread(g_hModule, 0);
        }

        return 0;
    }

    BOOL CALLBACK InitWatchdogOnce(PINIT_ONCE, PVOID, PVOID*)
    {
        if (!EnsureSharedConfigLoaded())
        {
            return TRUE;
        }

        wchar_t eventName[128] = {};
        swprintf_s(eventName, L"%ls%lu", FFNT_SHUTDOWN_EVENT_PREFIX, GetCurrentProcessId());
        g_hShutdownEvent = CreateEventW(nullptr, TRUE, FALSE, eventName);
        g_hWatchdogThread = CreateThread(nullptr, 0, WatchdogThreadProc, nullptr, 0, &g_watchdogThreadId);
        return TRUE;
    }

    struct ScopedCallbackRef
    {
        FfntSharedConfig* pConfig = nullptr;

        ~ScopedCallbackRef()
        {
            if (pConfig != nullptr)
            {
                InterlockedDecrement(&pConfig->activeCallbacks);
            }
        }
    };

    bool TryAcquireActiveIpc(ScopedCallbackRef& guard, HWND& ipcHwndOut)
    {
        ipcHwndOut = nullptr;
        InitOnceExecuteOnce(&g_initOnce, InitWatchdogOnce, nullptr, nullptr);

        FfntSharedConfig* pConfig = g_pConfig;
        if (pConfig != nullptr)
        {
            InterlockedIncrement(&pConfig->activeCallbacks);
            guard.pConfig = pConfig;
        }

        if (pConfig == nullptr ||
            InterlockedCompareExchange(&pConfig->failOpen, 0, 0) != 0 ||
            InterlockedCompareExchange(&pConfig->shutdownRequested, 0, 0) != 0)
        {
            InterlockedExchange(&g_interceptedMiddleDown, 0);
            return false;
        }

        HWND ipcHwnd = reinterpret_cast<HWND>(pConfig->ipcWindowHandle);
        if (ipcHwnd == nullptr || !IsWindow(ipcHwnd))
        {
            InterlockedExchange(&g_interceptedMiddleDown, 0);
            InterlockedExchange(&pConfig->failOpen, 1);
            InterlockedExchange(&pConfig->enabled, 0);
            InterlockedExchange(&pConfig->shutdownRequested, 1);
            return false;
        }

        ipcHwndOut = ipcHwnd;
        return true;
    }

    struct ScopedFlagReset
    {
        volatile LONG* pFlag = nullptr;

        ~ScopedFlagReset()
        {
            if (pFlag != nullptr)
            {
                InterlockedExchange(pFlag, 0);
            }
        }
    };

    bool QueryIpcBool(HWND ipcHwnd, UINT msg, POINT pt, LPARAM lParam)
    {
        LPARAM packedPt = MAKELPARAM(pt.x, pt.y);
        DWORD_PTR result = FFNT_RESULT_PASS_THROUGH;

        // Omit SMTO_BLOCK so Explorer's UI thread can service inbound messages without deadlocking
        LRESULT sent = SendMessageTimeoutW(
            ipcHwnd,
            msg,
            static_cast<WPARAM>(packedPt),
            lParam,
            SMTO_ABORTIFHUNG,
            100,
            &result);

        return sent != 0 && result == FFNT_RESULT_INTERCEPT;
    }

    bool TryHandleMiddleDown(FfntSharedConfig* pConfig, HWND ipcHwnd, POINT pt)
    {
        if (InterlockedCompareExchange(&pConfig->enabled, 0, 0) != 1)
        {
            return false;
        }

        if (InterlockedCompareExchange(&g_inMiddleQuery, 1, 0) != 0)
        {
            return false;
        }
        ScopedFlagReset reentrancyGuard{ &g_inMiddleQuery };

        LONG clickId = InterlockedIncrement(&g_middleClickSeq);
        if (clickId == 0)
        {
            clickId = InterlockedIncrement(&g_middleClickSeq);
        }

        if (QueryIpcBool(ipcHwnd, WM_FFNT_QUERY_MIDDLE_DOWN, pt, static_cast<LPARAM>(clickId)))
        {
            InterlockedExchange(&g_activeMiddleClickId, clickId);
            InterlockedExchange(&g_interceptedMiddleDown, 1);
            return true;
        }

        InterlockedExchange(&g_activeMiddleClickId, 0);
        InterlockedExchange(&g_interceptedMiddleDown, 0);
        return false;
    }

    bool TryHandleMiddleUp(HWND ipcHwnd, POINT pt)
    {
        if (InterlockedCompareExchange(&g_interceptedMiddleDown, 0, 1) != 1)
        {
            return false;
        }

        LONG clickId = InterlockedExchange(&g_activeMiddleClickId, 0);
        LPARAM packedPt = MAKELPARAM(pt.x, pt.y);
        PostMessageW(ipcHwnd, WM_FFNT_EXEC_MIDDLE_UP, static_cast<WPARAM>(packedPt), static_cast<LPARAM>(clickId));
        return true;
    }
}

extern "C" uint32_t __stdcall FFNT_GetContractVersion()
{
    return FFNT_CONTRACT_VERSION;
}

extern "C" LRESULT CALLBACK FFNT_GetMsgProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode != HC_ACTION || wParam != PM_REMOVE || lParam == 0)
    {
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    MSG* pMsg = reinterpret_cast<MSG*>(lParam);
    bool isPointerButtonMsg = (pMsg->message == WM_POINTERDOWN || pMsg->message == WM_POINTERUP);
    if (!isPointerButtonMsg && pMsg->message != WM_MOUSEWHEEL)
    {
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    ScopedCallbackRef callbackGuard;
    HWND ipcHwnd = nullptr;
    if (!TryAcquireActiveIpc(callbackGuard, ipcHwnd))
    {
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    FfntSharedConfig* pConfig = callbackGuard.pConfig;
    bool shouldPassThrough = true;

    if (isPointerButtonMsg)
    {
        bool isMiddleDown = false;
        bool isMiddleUp = false;
        UINT32 pointerId = GET_POINTERID_WPARAM(pMsg->wParam);
        POINTER_INFO pi = {};
        if (GetPointerInfo(pointerId, &pi))
        {
            isMiddleDown = (pMsg->message == WM_POINTERDOWN && pi.ButtonChangeType == POINTER_CHANGE_THIRDBUTTON_DOWN);
            isMiddleUp = (pMsg->message == WM_POINTERUP && pi.ButtonChangeType == POINTER_CHANGE_THIRDBUTTON_UP);
        }

        if (isMiddleUp && TryHandleMiddleUp(ipcHwnd, pMsg->pt))
        {
            pMsg->message = WM_NULL;
            shouldPassThrough = false;
        }
        else if (isMiddleDown && TryHandleMiddleDown(pConfig, ipcHwnd, pMsg->pt))
        {
            pMsg->message = WM_NULL;
            shouldPassThrough = false;
        }
    }
    else if (pMsg->message == WM_MOUSEWHEEL &&
             InterlockedCompareExchange(&pConfig->wheelEnabled, 0, 0) == 1)
    {
        short wheelDelta = GET_WHEEL_DELTA_WPARAM(pMsg->wParam);
        if (QueryIpcBool(ipcHwnd, WM_FFNT_QUERY_WHEEL, pMsg->pt, static_cast<LPARAM>(wheelDelta)))
        {
            pMsg->message = WM_NULL;
            shouldPassThrough = false;
        }
    }

    if (!shouldPassThrough)
    {
        return 0;
    }

    return CallNextHookEx(nullptr, nCode, wParam, lParam);
}

extern "C" LRESULT CALLBACK FFNT_MouseProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode != HC_ACTION || lParam == 0)
    {
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    if (wParam == WM_MOUSEMOVE)
    {
        DWORD now = GetTickCount();
        DWORD prev = static_cast<DWORD>(InterlockedCompareExchange(&g_lastHoverHintTick, 0, 0));
        if (static_cast<DWORD>(now - prev) >= 50 &&
            InterlockedCompareExchange(&g_lastHoverHintTick, static_cast<LONG>(now), static_cast<LONG>(prev)) == static_cast<LONG>(prev))
        {
            ScopedCallbackRef callbackGuard;
            HWND ipcHwnd = nullptr;
            if (TryAcquireActiveIpc(callbackGuard, ipcHwnd) &&
                (InterlockedCompareExchange(&callbackGuard.pConfig->enabled, 0, 0) == 1 ||
                 InterlockedCompareExchange(&callbackGuard.pConfig->wheelEnabled, 0, 0) == 1))
            {
                const MOUSEHOOKSTRUCT* pMove = reinterpret_cast<const MOUSEHOOKSTRUCT*>(lParam);
                LPARAM packedPt = MAKELPARAM(pMove->pt.x, pMove->pt.y);
                PostMessageW(ipcHwnd, WM_FFNT_HOVER_HINT, static_cast<WPARAM>(packedPt), reinterpret_cast<LPARAM>(pMove->hwnd));
            }
        }
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    if (wParam != WM_MBUTTONDOWN && wParam != WM_MBUTTONDBLCLK && wParam != WM_MBUTTONUP)
    {
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    ScopedCallbackRef callbackGuard;
    HWND ipcHwnd = nullptr;
    if (!TryAcquireActiveIpc(callbackGuard, ipcHwnd))
    {
        return CallNextHookEx(nullptr, nCode, wParam, lParam);
    }

    const MOUSEHOOKSTRUCT* pMhs = reinterpret_cast<const MOUSEHOOKSTRUCT*>(lParam);
    bool suppress = (wParam == WM_MBUTTONUP)
        ? TryHandleMiddleUp(ipcHwnd, pMhs->pt)
        : TryHandleMiddleDown(callbackGuard.pConfig, ipcHwnd, pMhs->pt);

    if (suppress)
    {
        return 1;
    }

    return CallNextHookEx(nullptr, nCode, wParam, lParam);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpvReserved)
{
    if (ul_reason_for_call == DLL_PROCESS_ATTACH)
    {
        g_hModule = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    else if (ul_reason_for_call == DLL_PROCESS_DETACH)
    {
        if (g_hShutdownEvent != nullptr)
        {
            SetEvent(g_hShutdownEvent);
        }
        if (g_hWatchdogThread != nullptr)
        {
            if (lpvReserved == nullptr && GetCurrentThreadId() != g_watchdogThreadId)
            {
                WaitForSingleObject(g_hWatchdogThread, 200);
            }
            CloseHandle(g_hWatchdogThread);
            g_hWatchdogThread = nullptr;
        }
        if (g_hShutdownEvent != nullptr)
        {
            CloseHandle(g_hShutdownEvent);
            g_hShutdownEvent = nullptr;
        }
        CleanupSharedState();
    }
    return TRUE;
}
