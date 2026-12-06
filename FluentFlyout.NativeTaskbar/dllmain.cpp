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

    InitOnceExecuteOnce(&g_initOnce, InitWatchdogOnce, nullptr, nullptr);

    FfntSharedConfig* pConfig = g_pConfig;
    if (pConfig != nullptr)
    {
        InterlockedIncrement(&pConfig->activeCallbacks);
    }

    MSG* pMsg = reinterpret_cast<MSG*>(lParam);
    bool shouldPassThrough = true;

    if (pConfig != nullptr &&
        InterlockedCompareExchange(&pConfig->failOpen, 0, 0) == 0 &&
        InterlockedCompareExchange(&pConfig->shutdownRequested, 0, 0) == 0)
    {
        HWND ipcHwnd = reinterpret_cast<HWND>(pConfig->ipcWindowHandle);
        if (ipcHwnd != nullptr && IsWindow(ipcHwnd))
        {
            bool isMiddleDown = (pMsg->message == WM_MBUTTONDOWN);
            bool isMiddleUp = (pMsg->message == WM_MBUTTONUP);

            if (!isMiddleDown && !isMiddleUp && (pMsg->message == WM_POINTERDOWN || pMsg->message == WM_POINTERUP))
            {
                UINT32 pointerId = GET_POINTERID_WPARAM(pMsg->wParam);
                POINTER_INFO pi = {};
                if (GetPointerInfo(pointerId, &pi))
                {
                    if (pMsg->message == WM_POINTERDOWN && pi.ButtonChangeType == POINTER_CHANGE_THIRDBUTTON_DOWN)
                    {
                        isMiddleDown = true;
                    }
                    else if (pMsg->message == WM_POINTERUP && pi.ButtonChangeType == POINTER_CHANGE_THIRDBUTTON_UP)
                    {
                        isMiddleUp = true;
                    }
                }
            }

            if (isMiddleUp &&
                InterlockedCompareExchange(&g_interceptedMiddleDown, 0, 1) == 1)
            {
                POINT pt = pMsg->pt;
                LPARAM packedPt = MAKELPARAM(pt.x, pt.y);
                PostMessageW(ipcHwnd, WM_FFNT_EXEC_MIDDLE_UP, static_cast<WPARAM>(packedPt), reinterpret_cast<LPARAM>(pMsg->hwnd));
                pMsg->message = WM_NULL;
                shouldPassThrough = false;
            }
            else if (isMiddleDown &&
                     InterlockedCompareExchange(&pConfig->enabled, 0, 0) == 1 &&
                     InterlockedCompareExchange(&pConfig->failOpen, 0, 0) == 0 &&
                     InterlockedCompareExchange(&pConfig->shutdownRequested, 0, 0) == 0)
            {
                POINT pt = pMsg->pt;
                LPARAM packedPt = MAKELPARAM(pt.x, pt.y);
                DWORD_PTR result = FFNT_RESULT_PASS_THROUGH;

                LRESULT sent = SendMessageTimeoutW(
                    ipcHwnd,
                    WM_FFNT_QUERY_MIDDLE_DOWN,
                    static_cast<WPARAM>(packedPt),
                    reinterpret_cast<LPARAM>(pMsg->hwnd),
                    SMTO_ABORTIFHUNG | SMTO_BLOCK,
                    250,
                    &result);

                if (sent != 0 && result == FFNT_RESULT_INTERCEPT)
                {
                    InterlockedExchange(&g_interceptedMiddleDown, 1);
                    pMsg->message = WM_NULL;
                    shouldPassThrough = false;
                }
                else
                {
                    InterlockedExchange(&g_interceptedMiddleDown, 0);
                }
            }
            else if (pMsg->message == WM_MOUSEWHEEL &&
                     InterlockedCompareExchange(&pConfig->wheelEnabled, 0, 0) == 1 &&
                     InterlockedCompareExchange(&pConfig->failOpen, 0, 0) == 0 &&
                     InterlockedCompareExchange(&pConfig->shutdownRequested, 0, 0) == 0)
            {
                POINT pt = pMsg->pt;
                LPARAM packedPt = MAKELPARAM(pt.x, pt.y);
                short wheelDelta = GET_WHEEL_DELTA_WPARAM(pMsg->wParam);
                DWORD_PTR result = FFNT_RESULT_PASS_THROUGH;

                LRESULT sent = SendMessageTimeoutW(
                    ipcHwnd,
                    WM_FFNT_QUERY_WHEEL,
                    static_cast<WPARAM>(packedPt),
                    static_cast<LPARAM>(wheelDelta),
                    SMTO_ABORTIFHUNG | SMTO_BLOCK,
                    250,
                    &result);

                if (sent != 0 && result == FFNT_RESULT_INTERCEPT)
                {
                    pMsg->message = WM_NULL;
                    shouldPassThrough = false;
                }
            }
        }
        else
        {
            InterlockedExchange(&g_interceptedMiddleDown, 0);
            // Connection broken: enforce fail-open and request shutdown
            InterlockedExchange(&pConfig->failOpen, 1);
            InterlockedExchange(&pConfig->enabled, 0);
            InterlockedExchange(&pConfig->shutdownRequested, 1);
        }
    }
    else
    {
        InterlockedExchange(&g_interceptedMiddleDown, 0);
    }

    if (pConfig != nullptr)
    {
        InterlockedDecrement(&pConfig->activeCallbacks);
    }

    if (!shouldPassThrough)
    {
        return 0;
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
