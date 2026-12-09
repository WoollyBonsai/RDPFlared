using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Shawn.Utils;

namespace _1RM.Utils
{
    /// <summary>
    /// Minecraft-style mouse confinement (ClipCursor) to the active remote desktop viewport
    /// so edge/corner gestures inside a remote Linux desktop stay inside the viewport,
    /// with a low-level keyboard hook for instant release (Ctrl+Alt+G or double-tap Right Ctrl).
    /// </summary>
    public sealed class MouseGrabService
    {
        public static MouseGrabService Instance { get; } = new MouseGrabService();

        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_G = 0x47;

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

        private IntPtr _hookHandle = IntPtr.Zero;
        private LowLevelKeyboardProc? _hookProc;
        private FrameworkElement? _capturedElement;
        private Window? _capturedWindow;
        private DateTime _lastRightCtrlUtc = DateTime.MinValue;
        private bool _isLocked;

        public bool IsLocked => _isLocked;
        public event Action<bool>? LockStateChanged;

        private MouseGrabService()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Release();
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

        public event Action? HotkeyLockRequested;
        public event Action? HotkeyReleased;

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                                || (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0
                                || (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0;
                bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
                               || (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
                               || (GetAsyncKeyState(VK_RMENU) & 0x8000) != 0;

                if (ctrlDown && altDown && info.vkCode == VK_G)
                {
                    DispatchHotkey();
                }
                else if (info.vkCode == VK_RCONTROL && !altDown)
                {
                    var now = DateTime.UtcNow;
                    if ((now - _lastRightCtrlUtc).TotalMilliseconds <= 350)
                    {
                        _lastRightCtrlUtc = DateTime.MinValue;
                        DispatchHotkey();
                    }
                    else
                    {
                        _lastRightCtrlUtc = now;
                    }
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
