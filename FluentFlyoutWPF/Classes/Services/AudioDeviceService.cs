// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyoutWPF.Models;
using NAudio.CoreAudioApi;
using System.Runtime.InteropServices;

namespace FluentFlyoutWPF.Classes.Services;

/// <summary>
/// Isolated compatibility layer for the undocumented Windows <c>IPolicyConfig</c> COM interface.
/// </summary>
/// <remarks>
/// Risk: <c>IPolicyConfig</c> and <c>CPolicyConfigClient</c> are undocumented Windows Core Audio
/// interfaces. Microsoft may change their vtable layout, CLSID, IID, or behavior in future Windows
/// updates. All calls must check returned HRESULTs and verify the resulting default endpoint via
/// the official <see cref="MMDeviceEnumerator"/> API.
/// </remarks>
internal static class PolicyConfigCompatibilityLayer
{
    public enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class CPolicyConfigClient { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint(
            [In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            [In, MarshalAs(UnmanagedType.U4)] ERole eRole);
        [PreserveSig] int SetEndpointVisibility();
    }

    public static int SetDefaultEndpoint(string deviceId, ERole role)
    {
        var policyConfig = (IPolicyConfig)new CPolicyConfigClient();
        return policyConfig.SetDefaultEndpoint(deviceId, role);
    }
}

public static class AudioDeviceService
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    public static List<AudioDeviceModel> GetPlaybackDevices(string? activeDefaultId = null)
    {
        var list = new List<AudioDeviceModel>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? currentDefault = activeDefaultId;
            if (string.IsNullOrEmpty(currentDefault))
            {
                try
                {
                    currentDefault = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)?.ID;
                }
                catch { }
            }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in devices)
            {
                list.Add(new AudioDeviceModel
                {
                    Id = dev.ID,
                    Name = dev.FriendlyName,
                    IsDefault = dev.ID.Equals(currentDefault, StringComparison.OrdinalIgnoreCase)
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to enumerate playback devices");
        }
        return list;
    }

    public static List<AudioDeviceModel> GetRecordingDevices(string? activeDefaultId = null)
    {
        var list = new List<AudioDeviceModel>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? currentDefault = activeDefaultId;
            if (string.IsNullOrEmpty(currentDefault))
            {
                try
                {
                    currentDefault = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)?.ID
                                  ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)?.ID
                                  ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)?.ID;
                }
                catch { }
            }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var dev in devices)
            {
                list.Add(new AudioDeviceModel
                {
                    Id = dev.ID,
                    Name = dev.FriendlyName,
                    IsDefault = dev.ID.Equals(currentDefault, StringComparison.OrdinalIgnoreCase)
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to enumerate recording devices");
        }
        return list;
    }

    public static bool SetDefaultPlaybackDevice(string deviceId)
    {
        return SetDefaultEndpoint(deviceId, DataFlow.Render);
    }

    public static bool SetDefaultRecordingDevice(string deviceId)
    {
        return SetDefaultEndpoint(deviceId, DataFlow.Capture);
    }

    private static bool SetDefaultEndpoint(string deviceId, DataFlow dataFlow)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;

        try
        {
            PolicyConfigCompatibilityLayer.ERole[] roles =
            [
                PolicyConfigCompatibilityLayer.ERole.eConsole,
                PolicyConfigCompatibilityLayer.ERole.eMultimedia,
                PolicyConfigCompatibilityLayer.ERole.eCommunications
            ];

            foreach (var role in roles)
            {
                int hr = PolicyConfigCompatibilityLayer.SetDefaultEndpoint(deviceId, role);
                if (hr < 0)
                {
                    Logger.Error("SetDefaultEndpoint failed for device {0} ({1}), role {2}, HRESULT 0x{3:X8}", deviceId, dataFlow, role, hr);
                    return false;
                }
            }

            using var enumerator = new MMDeviceEnumerator();
            string? actualId = dataFlow == DataFlow.Render
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)?.ID
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)?.ID
                  ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)?.ID
                  ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)?.ID;

            if (!string.Equals(actualId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Warn("Default {0} endpoint verification failed for {1}: actual default is {2}", dataFlow, deviceId, actualId ?? "<null>");
                return false;
            }

            Logger.Info("Successfully set and verified default {0} audio endpoint to {1}", dataFlow, deviceId);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to set default {0} endpoint {1}", dataFlow, deviceId);
            return false;
        }
    }
}
