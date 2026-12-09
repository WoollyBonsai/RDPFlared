using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Input;
using _1RM.Model;
using _1RM.Service;
using _1RM.Utils;
using _1RM.Utils.Tracing;
using Shawn.Utils;
using Shawn.Utils.Wpf;
using Shawn.Utils.Wpf.FileSystem;

namespace _1RM.View.Settings.General
{
    public class GeneralSettingViewModel : NotifyPropertyChangedBase
    {
        private readonly ConfigurationService _configurationService;
        private readonly LanguageService _languageService;

        public GeneralSettingViewModel(ConfigurationService configurationService, LanguageService languageService)
        {
            _configurationService = configurationService;
            _languageService = languageService;
        }


        public Dictionary<string, string> Languages => _languageService.LanguageCode2Name;
        public string Language
        {
            get => _configurationService.General.CurrentLanguageCode;
            set
            {
                Debug.Assert(Languages.ContainsKey(value));
                if (SetAndNotifyIfChanged(ref _configurationService.General.CurrentLanguageCode, value))
                {
                    // reset lang service
                    _languageService.SetLanguage(value);
                    _configurationService.Save();
                }
            }
        }

        public bool DoNotCheckNewVersion
        {
            get => _configurationService.General.DoNotCheckNewVersion;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.DoNotCheckNewVersion, value))
                {
                    _configurationService.Save();
                    IoC.Get<AboutPageViewModel>().StartVersionCheckTimer();
                }
            }
        }

        private bool _appStartAutomatically = false;
        public bool AppStartAutomatically
        {
            get => _appStartAutomatically;
            set
            {
                ConfigurationService.SetSelfStart(value);
                _appStartAutomatically = value;
                RaisePropertyChanged();
            }
        }

        public int CloseButtonBehavior
        {
            get => _configurationService.General.CloseButtonBehavior;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.CloseButtonBehavior, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public bool ConfirmBeforeClosingSession
        {
            get => _configurationService.General.ConfirmBeforeClosingSession;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.ConfirmBeforeClosingSession, value))
                {
                    _configurationService.Save();
                }
            }
        }


        public bool ShowSessionIconInSessionWindow
        {
            get => _configurationService.General.ShowSessionIconInSessionWindow;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.ShowSessionIconInSessionWindow, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public string LogPath => SimpleLogHelper.GetFileFullName();

        public SimpleLogHelper.EnumLogLevel LogLevel
        {
            get => SimpleLogHelper.WriteLogLevel;
            set
            {
                if (SimpleLogHelper.WriteLogLevel != value)
                {
                    SimpleLogHelper.WriteLogLevel = value;
                    SimpleLogHelper.PrintLogLevel = value;
                    _configurationService.General.LogLevel = (int)value;
                    RaisePropertyChanged();
                    _configurationService.Save();
                }
            }
        }

        //public bool TabAutoFocusContent
        //{
        //    get => _configurationService.General.TabAutoFocusContent;
        //    set
        //    {
        //        if (SetAndNotifyIfChanged(ref _configurationService.General.TabAutoFocusContent, value))
        //        {
        //            _configurationService.Save();
        //        }
        //    }
        //}

        public bool CopyPortWhenCopyAddress
        {
            get => _configurationService.General.CopyPortWhenCopyAddress;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.CopyPortWhenCopyAddress, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public bool TabWindowCloseButtonOnLeft
        {
            get => _configurationService.General.TabWindowCloseButtonOnLeft;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.TabWindowCloseButtonOnLeft, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public bool TabWindowSetFocusToLocalDesktopOnMouseLeaveRdpWindow
        {
            get => _configurationService.General.TabWindowSetFocusToLocalDesktopOnMouseLeaveRdpWindow;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.TabWindowSetFocusToLocalDesktopOnMouseLeaveRdpWindow, value))
                {
                    _configurationService.Save();
                    IoC.Get<SessionControlService>().UpdateTabFocusWatchers();
                }
            }
        }

        public bool WarpUseHttp2FirewallSafe
        {
            get => _configurationService.General.WarpUseHttp2FirewallSafe;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.WarpUseHttp2FirewallSafe, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public int SessionViewportBezelPx
        {
            get => _configurationService.General.SessionViewportBezelPx;
            set
            {
                var clamped = Math.Clamp(value, 0, 32);
                if (SetAndNotifyIfChanged(ref _configurationService.General.SessionViewportBezelPx, clamped))
                {
                    _configurationService.Save();
                    GlobalEventHelper.OnSessionViewportBezelChanged?.Invoke();
                }
            }
        }

        public bool AutoLockMouseInRemoteSession
        {
            get => _configurationService.General.AutoLockMouseInRemoteSession;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.AutoLockMouseInRemoteSession, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public string MouseLockHotkeyText => MouseGrabService.Instance.HotkeyDisplayString;

        public string AutoLockMouseLabel => $"Auto-lock mouse inside RDP/VNC viewport on click (toggle with {MouseLockHotkeyText})";

        public bool SetMouseLockShortcut(ModifierKeys modifiers, Key key)
        {
            if (!MouseGrabService.IsValidShortcut(modifiers, key))
                return false;

            if (!MouseGrabService.Instance.ConfigureShortcut(modifiers, key))
                return false;

            _configurationService.General.MouseLockHotkeyModifiers = modifiers;
            _configurationService.General.MouseLockHotkeyKey = key;
            _configurationService.Save();
            RaisePropertyChanged(nameof(MouseLockHotkeyText));
            RaisePropertyChanged(nameof(AutoLockMouseLabel));
            GlobalEventHelper.OnMouseLockHotkeyChanged?.Invoke();
            return true;
        }

        private RelayCommand? _cmdResetMouseLockHotkey = null;
        public RelayCommand CmdResetMouseLockHotkey => _cmdResetMouseLockHotkey ??= new RelayCommand((_) =>
        {
            SetMouseLockShortcut(MouseGrabService.DefaultModifiers, MouseGrabService.DefaultKey);
        });

        private RelayCommand? _cmdExploreTo = null;
        public RelayCommand CmdExploreTo
        {
            get
            {
                return _cmdExploreTo ??= new RelayCommand((o) =>
                {
                    try
                    {
                        SelectFileHelper.OpenInExplorerAndSelect(LogPath);
                    }
                    catch (Exception e)
                    {
                        UnifyTracing.Error(e);
                    }
                });
            }
        }
    }
}
