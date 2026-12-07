// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

#pragma once

#include <windows.h>
#include <cstdint>

#define FFNT_CONTRACT_VERSION 4u

// Custom window messages sent from NativeTaskbar DLL to FluentFlyout's IPC window.
// wParam: packed screen coordinates (GET_X_LPARAM / GET_Y_LPARAM)
// lParam: click sequence id, target HWND, or wheel delta
#define WM_FFNT_QUERY_MIDDLE_DOWN (WM_APP + 0x401)
#define WM_FFNT_EXEC_MIDDLE_UP    (WM_APP + 0x402)
#define WM_FFNT_QUERY_WHEEL       (WM_APP + 0x403)
#define WM_FFNT_HOVER_HINT        (WM_APP + 0x404)

// Return values for WM_FFNT_QUERY_MIDDLE_DOWN
#define FFNT_RESULT_PASS_THROUGH 0
#define FFNT_RESULT_INTERCEPT    1

// Shared state name format: Local\FluentFlyout_NativeTaskbar_<pid>
#define FFNT_SHARED_MEM_PREFIX L"Local\\FluentFlyout_NativeTaskbar_"
#define FFNT_SHUTDOWN_EVENT_PREFIX L"Local\\FluentFlyout_NativeTaskbar_Shutdown_"

#pragma pack(push, 1)
struct FfntSharedConfig
{
    uint32_t contractVersion;
    uint32_t hostProcessId;
    uint64_t ipcWindowHandle;
    volatile LONG enabled;
    volatile LONG wheelEnabled;
    volatile LONG failOpen;
    volatile LONG shutdownRequested;
    volatile LONG activeCallbacks;
};
#pragma pack(pop)

extern "C"
{
    __declspec(dllexport) uint32_t __stdcall FFNT_GetContractVersion();
    __declspec(dllexport) LRESULT CALLBACK FFNT_GetMsgProc(int nCode, WPARAM wParam, LPARAM lParam);
    __declspec(dllexport) LRESULT CALLBACK FFNT_MouseProc(int nCode, WPARAM wParam, LPARAM lParam);
}
