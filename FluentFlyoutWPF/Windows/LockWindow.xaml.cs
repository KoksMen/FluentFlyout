// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes;
using MicaWPF.Controls;
using System.Windows;
using System.Windows.Media.Animation;
using static FluentFlyoutWPF.Classes.Utils.MonitorUtil;


namespace FluentFlyoutWPF.Windows;

/// <summary>
/// Interaction logic for LockWindow.xaml
/// </summary>
public partial class LockWindow : MicaWindow
{
    private CancellationTokenSource cts;
    private MainWindow _mainWindow = (MainWindow)Application.Current.MainWindow;
    private bool _isHiding = true;
    private MonitorInfo _openedMonitor;

    public LockWindow()
    {
        DataContext = SettingsManager.Current;
        WindowHelper.SetNoActivate(this);
        WindowHelper.HideFromTaskSwitcher(this);
        InitializeComponent();
        WindowHelper.SetTopmost(this);
        CustomWindowChrome.CaptionHeight = 0;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Top = -9999; // start off-screen
        Left = SystemParameters.WorkArea.Width / 2 - Width / 2;
        cts = new CancellationTokenSource();
    }

private void HideAllIcons()
    {
        LockSymbol.Visibility = Visibility.Collapsed;
        LangSymbol.Visibility = Visibility.Collapsed;
        MicSymbol.Visibility = Visibility.Collapsed;
        MicOffSymbol.Visibility = Visibility.Collapsed;
        SpeakerSymbol.Visibility = Visibility.Collapsed;
        SpeakerMuteSymbol.Visibility = Visibility.Collapsed;
    }

    private void setStatus(string key, bool isOn)
    {
        Dispatcher.Invoke(() =>
        {
            HideAllIcons();
            LockSymbol.Visibility = Visibility.Visible;
            if (key == "Insert")
            {
                // not sure how to properly check if overwrite or insert as every program has different behavior
                //if (isOn) LockTextBlock.Text = "Insert mode";
                //else LockTextBlock.Text = "Overwrite mode";
                LockTextBlock.Text = FindResource("LockWindow_InsertPressed").ToString();
                isOn = true;
            }
            else LockTextBlock.Text = key + " " + (isOn ? FindResource("LockWindow_LockOn").ToString() : FindResource("LockWindow_LockOff").ToString());

            LockTextBlock.FontWeight = SettingsManager.Current.LockKeysBoldUi ? FontWeights.Medium : FontWeights.Normal;

            double targetOpacity = isOn ? 1.0 : 0.2;
            double targetWidth = isOn ? 60.0 : 36.0;

            double targetShackleAngle = isOn ? 0.0 : 25.0;
            double targetShackleBounceY = 0.0;

            int msDuration = (int)(MainWindow.getDuration() / 1.5);

            if (SettingsManager.Current.LockKeysAnimated)
            {
                // animate indicator opacity
                var opacityAnim = new DoubleAnimation
                {
                    To = targetOpacity,
                    Duration = TimeSpan.FromMilliseconds(msDuration),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                LockIndicatorRectangle.BeginAnimation(OpacityProperty, opacityAnim);

                // animate indicator width
                var widthAnim = new DoubleAnimation
                {
                    To = targetWidth,
                    Duration = TimeSpan.FromMilliseconds(msDuration),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                LockIndicatorRectangle.BeginAnimation(WidthProperty, widthAnim);

                // animate shackle rotation (open/close)
                var rotationAnim = new DoubleAnimation
                {
                    To = targetShackleAngle,
                    Duration = TimeSpan.FromMilliseconds(msDuration),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                ShackleRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, rotationAnim);

                // animate shackle bounce
                var bounceAnim = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(msDuration)
                };
                bounceAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.1),
                    new CubicEase { EasingMode = EasingMode.EaseOut }));
                bounceAnim.KeyFrames.Add(new EasingDoubleKeyFrame(targetShackleBounceY, KeyTime.FromPercent(1.0),
                    new CubicEase { EasingMode = EasingMode.EaseInOut }));
                ShackleBounce.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, bounceAnim);

            }
            else
            {
                LockIndicatorRectangle.BeginAnimation(OpacityProperty, null);
                LockIndicatorRectangle.BeginAnimation(WidthProperty, null);
                ShackleRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
                ShackleBounce.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);

                LockIndicatorRectangle.Opacity = targetOpacity;
                LockIndicatorRectangle.Width = targetWidth;
                ShackleRotation.Angle = targetShackleAngle;
                ShackleBounce.Y = targetShackleBounceY;
            }
        });
    }

    public async void ShowLockFlyout(string? key, bool isOn)
    {
        if (string.IsNullOrEmpty(key)) return;

        if (SettingsManager.Current.LockKeysAcrylicWindowEnabled)
        {
            WindowBlurHelper.EnableBlur(this);
        }
        else
        {
            WindowBlurHelper.DisableBlur(this);
        }

        // lengthen the window width to fit longer translated texts
        if (LocalizationManager.LanguageCode != "en")
        {
            Width = LocalizationManager.maxLength + 56.0; //Max length of the text + extra space for the icon and padding
        }
        else
        {
            Width = 160; // default width
        }

        setStatus(key, isOn);

        if (_isHiding)
        {
            _isHiding = false;
            _openedMonitor = GetPreferredTargetDisplay();
            _mainWindow.OpenAnimation(window: this, alwaysBottom: true, selectedMonitor: _openedMonitor);
        }
        cts.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(SettingsManager.Current.LockKeysDuration, token);
                _mainWindow.CloseAnimation(window: this, selectedMonitor: _openedMonitor);
                _isHiding = true;
                await Task.Delay(MainWindow.getDuration());
                if (_isHiding == false) return;

                WindowHelper.SetVisibility(this, false);
                break;
            }
        }
        catch (TaskCanceledException)
        {
            // do nothing
        }
    }

    public async void ShowLanguageFlyout(string langText)
    {
        if (string.IsNullOrEmpty(langText)) return;

        if (SettingsManager.Current.LockKeysAcrylicWindowEnabled)
        {
            WindowBlurHelper.EnableBlur(this);
        }
        else
        {
            WindowBlurHelper.DisableBlur(this);
        }

        Width = Math.Max(180, langText.Length * 9 + 60);

        Dispatcher.Invoke(() =>
        {
            HideAllIcons();
            LangSymbol.Visibility = Visibility.Visible;
            LockTextBlock.Text = langText;
            LockTextBlock.FontWeight = SettingsManager.Current.LockKeysBoldUi ? FontWeights.Medium : FontWeights.Normal;
            LockIndicatorRectangle.Opacity = 1.0;
            LockIndicatorRectangle.Width = 60.0;
        });

        if (_isHiding)
        {
            _isHiding = false;
            _openedMonitor = GetPreferredTargetDisplay();
            _mainWindow.OpenAnimation(window: this, alwaysBottom: true, selectedMonitor: _openedMonitor);
        }
        cts.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(SettingsManager.Current.LockKeysDuration, token);
                _mainWindow.CloseAnimation(window: this, selectedMonitor: _openedMonitor);
                _isHiding = true;
                await Task.Delay(MainWindow.getDuration());
                if (_isHiding == false) return;

                WindowHelper.SetVisibility(this, false);
                break;
            }
        }
        catch (TaskCanceledException)
        {
            // do nothing
        }
    }


    public async void ShowMicrophoneFlyout(bool isMuted)
    {
        if (SettingsManager.Current.LockKeysAcrylicWindowEnabled)
        {
            WindowBlurHelper.EnableBlur(this);
        }
        else
        {
            WindowBlurHelper.DisableBlur(this);
        }

        Dispatcher.Invoke(() =>
        {
            HideAllIcons();
            if (isMuted)
                MicOffSymbol.Visibility = Visibility.Visible;
            else
                MicSymbol.Visibility = Visibility.Visible;

            string text = isMuted
                ? (FindResource("MicrophoneMutedText")?.ToString() ?? "Microphone Off")
                : (FindResource("MicrophoneUnmutedText")?.ToString() ?? "Microphone On");
            LockTextBlock.Text = text;
            LockTextBlock.FontWeight = SettingsManager.Current.LockKeysBoldUi ? FontWeights.Medium : FontWeights.Normal;

            double targetOpacity = isMuted ? 0.3 : 1.0;
            double targetWidth = isMuted ? 36.0 : 60.0;
            LockIndicatorRectangle.Opacity = targetOpacity;
            LockIndicatorRectangle.Width = targetWidth;

            Width = Math.Max(190, text.Length * 9 + 60);
        });

        if (_isHiding)
        {
            _isHiding = false;
            _openedMonitor = GetPreferredTargetDisplay();
            _mainWindow.OpenAnimation(window: this, alwaysBottom: true, selectedMonitor: _openedMonitor);
        }
        cts.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(SettingsManager.Current.LockKeysDuration, token);
                _mainWindow.CloseAnimation(window: this, selectedMonitor: _openedMonitor);
                _isHiding = true;
                await Task.Delay(MainWindow.getDuration());
                if (_isHiding == false) return;

                WindowHelper.SetVisibility(this, false);
                break;
            }
        }
        catch (TaskCanceledException)
        {
        }
    }

public async void ShowSoundMuteFlyout(bool isMuted)
    {
        if (SettingsManager.Current.LockKeysAcrylicWindowEnabled)
        {
            WindowBlurHelper.EnableBlur(this);
        }
        else
        {
            WindowBlurHelper.DisableBlur(this);
        }

        Dispatcher.Invoke(() =>
        {
            HideAllIcons();
            if (isMuted)
                SpeakerMuteSymbol.Visibility = Visibility.Visible;
            else
                SpeakerSymbol.Visibility = Visibility.Visible;

            string text = isMuted
                ? (FindResource("SoundMutedText")?.ToString() ?? "Sound Off")
                : (FindResource("SoundUnmutedText")?.ToString() ?? "Sound On");
            LockTextBlock.Text = text;
            LockTextBlock.FontWeight = SettingsManager.Current.LockKeysBoldUi ? FontWeights.Medium : FontWeights.Normal;

            double targetOpacity = isMuted ? 0.3 : 1.0;
            double targetWidth = isMuted ? 36.0 : 60.0;
            LockIndicatorRectangle.Opacity = targetOpacity;
            LockIndicatorRectangle.Width = targetWidth;

            Width = Math.Max(200, text.Length * 9 + 60);
        });

        if (_isHiding)
        {
            _isHiding = false;
            _openedMonitor = GetPreferredTargetDisplay();
            _mainWindow.OpenAnimation(window: this, alwaysBottom: true, selectedMonitor: _openedMonitor);
        }
        cts.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(SettingsManager.Current.LockKeysDuration, token);
                _mainWindow.CloseAnimation(window: this, selectedMonitor: _openedMonitor);
                _isHiding = true;
                await Task.Delay(MainWindow.getDuration());
                if (_isHiding == false) return;

                WindowHelper.SetVisibility(this, false);
                break;
            }
        }
        catch (TaskCanceledException)
        {
        }
    }

    private static MonitorInfo GetPreferredTargetDisplay()
    {
        return SettingsManager.Current.LockKeysMonitorPreference switch
        {
            1 => GetMonitorWithFocusedWindow(),
            2 => GetMonitorWithCursor(),
            _ => GetSelectedMonitor(SettingsManager.Current.FlyoutSelectedMonitor),
        };
    }

}