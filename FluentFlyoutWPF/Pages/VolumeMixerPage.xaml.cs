// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using System.Windows;
using System.Windows.Controls;

namespace FluentFlyoutWPF.Pages;

public partial class VolumeMixerPage : Page
{
    public VolumeMixerPage()
    {
        InitializeComponent();
        DataContext = SettingsManager.Current;
    }

    private async void UnlockPremiumButton_Click(object sender, RoutedEventArgs e)
    {
        LicenseManager.UnlockPremium(sender);
    }

    private void TaskbarAppMiddleClickMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled &&
            !SettingsManager.Current.TaskbarAppMiddleClickMuteWarningAcknowledged)
        {
            string title = Application.Current.TryFindResource("TaskbarAppMiddleClickMuteWarningTitle") as string
                ?? "Replace Windows Middle-Click?";
            string message = Application.Current.TryFindResource("TaskbarAppMiddleClickMuteWarningMessage") as string
                ?? "Middle-clicking an app icon on the taskbar normally opens a new window in Windows. Enabling this option replaces that behavior with muting/unmuting the app's audio sessions when audio is playing.";

            var result = MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (result == MessageBoxResult.OK)
            {
                SettingsManager.Current.TaskbarAppMiddleClickMuteWarningAcknowledged = true;
            }
            else
            {
                SettingsManager.Current.TaskbarAppMiddleClickMuteEnabled = false;
            }
        }
    }
}