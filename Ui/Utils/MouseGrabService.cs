using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Shawn.Utils;

namespace _1RM.Utils
{
    /// <summary>
    /// Minecraft-style mouse confinement (ClipCursor) to the active remote desktop viewport
    /// so edge/corner gestures inside a remote Linux desktop stay inside the viewport,
    /// with a customizable low-level keyboard hook for instant lock/release (default: Ctrl+Alt+Shift+M).
    /// </summary>
    public sealed class MouseGrabService
    {
        public static MouseGrabService Instance { get; } = new MouseGrabService();

        public const ModifierKeys DefaultModifiers = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
        public const Key DefaultKey = Key.M;

        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public int vkCode;
            public int scanCode;
            public int flags;
            public int time;
            public IntPtr dwExtraInfo;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ClipCursor(ref RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ClipCursor(IntPtr lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        private readonly object _hotkeyLock = new object();
        private IntPtr _hookHandle = IntPtr.Zero;
        private LowLevelKeyboardProc? _hookProc;
        private FrameworkElement? _capturedElement;
        private Window? _capturedWindow;
        private bool _isLocked;
        private ModifierKeys _hotkeyModifiers = DefaultModifiers;
        private Key _hotkeyKey = DefaultKey;
        private int _targetVirtualKey = KeyInterop.VirtualKeyFromKey(DefaultKey);

        public bool IsLocked => _isLocked;
        public bool IsRecordingSuspended { get; set; }
        public ModifierKeys HotkeyModifiers
        {
            get { lock (_hotkeyLock) return _hotkeyModifiers; }
        }
        public Key HotkeyKey
        {
            get { lock (_hotkeyLock) return _hotkeyKey; }
        }
        public string HotkeyDisplayString
        {
            get
            {
                lock (_hotkeyLock)
                {
                    return FormatShortcut(_hotkeyModifiers, _hotkeyKey);
                }
            }
        }

        public event Action<bool>? LockStateChanged;
        public event Action? HotkeyLockRequested;
        public event Action? HotkeyReleased;

        private MouseGrabService()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Release();
        }

        public static bool IsModifierKey(Key key)
        {
            return key is Key.LeftCtrl or Key.RightCtrl
                or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift
                or Key.LWin or Key.RWin;
        }

        public static bool IsStandaloneNonTypingKey(Key key)
        {
            if (key is >= Key.F1 and <= Key.F24)
                return true;
            return key is Key.Pause or Key.Scroll or Key.Insert or Key.PrintScreen
                or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Apps;
        }

        /// <summary>
        /// Validates whether a (modifiers, key) tuple is safe to bind as the mouse lock/release toggle.
        /// Plain typing keys require at least one modifier so the user cannot accidentally lock themselves out of typing.
        /// Function and navigation utility keys (e.g. ScrollLock, Pause, F12) may be used with or without modifiers.
        /// </summary>
        public static bool IsValidShortcut(ModifierKeys modifiers, Key key)
        {
            if (key == Key.None || IsModifierKey(key))
                return false;

            if (key is Key.System or Key.ImeProcessed or Key.DeadCharProcessed
                or Key.Clear or Key.OemClear or Key.CapsLock or Key.Sleep)
                return false;

            if (key == Key.Escape && modifiers == ModifierKeys.None)
                return false;

            if (modifiers == ModifierKeys.None && !IsStandaloneNonTypingKey(key))
                return false;

            return KeyInterop.VirtualKeyFromKey(key) > 0;
        }

        public static string FormatShortcut(ModifierKeys modifiers, Key key)
        {
            if (key == Key.None)
                key = DefaultKey;

            var parts = new List<string>(5);
            if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
            parts.Add(FormatKeyName(key));
            return string.Join(" + ", parts);
        }

        private static string FormatKeyName(Key key)
        {
            if (key is >= Key.D0 and <= Key.D9)
                return ((int)(key - Key.D0)).ToString();

            return key switch
            {
                Key.Scroll => "ScrollLock",
                Key.Back => "Backspace",
                Key.Return => "Enter",
                Key.Capital => "CapsLock",
                Key.PrintScreen => "PrtSc",
                Key.PageUp => "PageUp",
                Key.PageDown => "PageDown",
                Key.OemTilde => "`",
                Key.OemMinus => "-",
                Key.OemPlus => "=",
                Key.OemOpenBrackets => "[",
                Key.OemCloseBrackets => "]",
                Key.OemPipe => "\\",
                Key.OemSemicolon => ";",
                Key.OemQuotes => "'",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                Key.OemQuestion => "/",
                _ => key.ToString()
            };
        }

        public bool ConfigureShortcut(ModifierKeys modifiers, Key key)
        {
            if (!IsValidShortcut(modifiers, key))
            {
                modifiers = DefaultModifiers;
                key = DefaultKey;
            }

            var vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk <= 0)
                return false;

            lock (_hotkeyLock)
            {
                _hotkeyModifiers = modifiers;
                _hotkeyKey = key;
                _targetVirtualKey = vk;
            }
            return true;
        }

        public void EnsureHotkeyHookInstalled()
        {
            if (_hookHandle != IntPtr.Zero)
                return;

            try
            {
                _hookProc = HookCallback;
                using var curProcess = Process.GetCurrentProcess();
                using var curModule = curProcess.MainModule;
                var hMod = GetModuleHandle(curModule?.ModuleName);
                _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, hMod, 0);
            }
            catch (Exception ex)
            {
                SimpleLogHelper.Warning($"MouseGrabService: Failed to install keyboard hook: {ex.Message}");
            }
        }

        public void UninstallHotkeyHook()
        {
            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookHandle); } catch { /* ignored */ }
                _hookHandle = IntPtr.Zero;
            }
            _hookProc = null;
        }

        public bool LockToElement(FrameworkElement element, Window? ownerWindow)
        {
            if (element == null || !element.IsVisible || element.ActualWidth < 20 || element.ActualHeight < 20)
                return false;

            if (ownerWindow != null && !ownerWindow.IsActive)
                return false;

            try
            {
                var topLeft = element.PointToScreen(new Point(0, 0));
                var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));

                var rect = new RECT
                {
                    Left = (int)Math.Ceiling(topLeft.X),
                    Top = (int)Math.Ceiling(topLeft.Y),
                    Right = (int)Math.Floor(bottomRight.X),
                    Bottom = (int)Math.Floor(bottomRight.Y),
                };

                if (rect.Right - rect.Left < 20 || rect.Bottom - rect.Top < 20)
                    return false;

                EnsureHotkeyHookInstalled();

                if (!ClipCursor(ref rect))
                    return false;

                if (_capturedWindow != ownerWindow)
                {
                    DetachWindowEvents();
                    _capturedWindow = ownerWindow;
                    if (_capturedWindow != null)
                    {
                        _capturedWindow.Deactivated += OnWindowDeactivatedOrClosed;
                        _capturedWindow.Closed += OnWindowDeactivatedOrClosed;
                        _capturedWindow.StateChanged += OnWindowStateChanged;
                    }
                }

                _capturedElement = element;
                if (!_isLocked)
                {
                    _isLocked = true;
                    LockStateChanged?.Invoke(true);
                }
                return true;
            }
            catch (Exception ex)
            {
                SimpleLogHelper.Debug($"MouseGrabService: LockToElement error: {ex.Message}");
                return false;
            }
        }

        public void UpdateClipRectIfLocked(FrameworkElement element, Window? ownerWindow)
        {
            if (!_isLocked || !ReferenceEquals(_capturedElement, element))
                return;
            LockToElement(element, ownerWindow);
        }

        public void Release()
        {
            try
            {
                ClipCursor(IntPtr.Zero);
            }
            catch
            {
                // ignored
            }

            _capturedElement = null;
            DetachWindowEvents();

            if (_isLocked)
            {
                _isLocked = false;
                LockStateChanged?.Invoke(false);
            }
        }

        private void DetachWindowEvents()
        {
            if (_capturedWindow != null)
            {
                _capturedWindow.Deactivated -= OnWindowDeactivatedOrClosed;
                _capturedWindow.Closed -= OnWindowDeactivatedOrClosed;
                _capturedWindow.StateChanged -= OnWindowStateChanged;
                _capturedWindow = null;
            }
        }

        private void OnWindowDeactivatedOrClosed(object? sender, EventArgs e)
        {
            Release();
        }

        private void OnWindowStateChanged(object? sender, EventArgs e)
        {
            if (_capturedWindow?.WindowState == WindowState.Minimized)
            {
                Release();
            }
        }

        public bool MatchesShortcut(int vkCode, ModifierKeys actualModifiers)
        {
            lock (_hotkeyLock)
            {
                return vkCode == _targetVirtualKey && actualModifiers == _hotkeyModifiers;
            }
        }

        private static bool IsKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

        private static ModifierKeys GetPressedModifiers()
        {
            var mods = ModifierKeys.None;
            if (IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL))
                mods |= ModifierKeys.Control;
            if (IsKeyDown(VK_MENU) || IsKeyDown(VK_LMENU) || IsKeyDown(VK_RMENU))
                mods |= ModifierKeys.Alt;
            if (IsKeyDown(VK_SHIFT) || IsKeyDown(VK_LSHIFT) || IsKeyDown(VK_RSHIFT))
                mods |= ModifierKeys.Shift;
            if (IsKeyDown(VK_LWIN) || IsKeyDown(VK_RWIN))
                mods |= ModifierKeys.Windows;
            return mods;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !IsRecordingSuspended && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var pressedMods = GetPressedModifiers();
                if (MatchesShortcut(info.vkCode, pressedMods))
                {
                    DispatchHotkey();
                }
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private void DispatchHotkey()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                if (_isLocked)
                {
                    Release();
                    HotkeyReleased?.Invoke();
                }
                else
                {
                    HotkeyLockRequested?.Invoke();
                }
                return;
            }

            dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (_isLocked)
                {
                    Release();
                    HotkeyReleased?.Invoke();
                }
                else
                {
                    HotkeyLockRequested?.Invoke();
                }
            }));
        }
    }
}
