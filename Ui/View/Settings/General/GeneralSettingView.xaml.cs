using System;
using System.Threading.Tasks;
using _1RM.Service;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using _1RM.Utils;
using Stylet;
using Shawn.Utils;

namespace _1RM.View.Settings.General
{
    /// <summary>
    /// GeneralSettingView.xaml 的交互逻辑
    /// </summary>
    public partial class GeneralSettingView : UserControl
    {
        public GeneralSettingView()
        {
            InitializeComponent();
            Task.Factory.StartNew(async () =>
            {
                var b = await SecondaryVerificationHelper.GetEnabled();
                Execute.OnUIThread(() =>
                {
                    CbRequireWindowsPasswordBeforeSensitiveOperation.IsChecked = b;
                });
            });
        }

        private async void CbRequireWindowsPasswordBeforeSensitiveOperation_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (DataContext is GeneralSettingViewModel vm && sender is CheckBox cb)
            {
                var ret = await SecondaryVerificationHelper.VerifyAsyncUi();
                if (ret == true)
                {
                    cb.IsChecked = cb.IsChecked != true;
                    SecondaryVerificationHelper.SetEnabled(cb.IsChecked == true);
                }
            }
        }

        private void TbMouseLockShortcut_OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            MouseGrabService.Instance.IsRecordingSuspended = true;
            if (sender is TextBox tb)
            {
                tb.Text = "Press shortcut... (Esc to cancel)";
            }
        }

        private void TbMouseLockShortcut_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            MouseGrabService.Instance.IsRecordingSuspended = false;
            if (sender is TextBox tb && DataContext is GeneralSettingViewModel vm)
            {
                tb.Text = vm.MouseLockHotkeyText;
            }
        }

        private void TbMouseLockShortcut_OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            if (DataContext is not GeneralSettingViewModel vm || sender is not TextBox tb)
                return;

            var key = e.Key switch
            {
                Key.System => e.SystemKey,
                Key.ImeProcessed => e.ImeProcessedKey,
                Key.DeadCharProcessed => e.DeadCharProcessedKey,
                _ => e.Key
            };

            var modifiers = Keyboard.Modifiers;
            if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
                modifiers |= ModifierKeys.Windows;

            if (modifiers == ModifierKeys.None && key == Key.Escape)
            {
                Keyboard.ClearFocus();
                return;
            }

            if (MouseGrabService.IsModifierKey(key))
                return;

            if (vm.SetMouseLockShortcut(modifiers, key))
            {
                Keyboard.ClearFocus();
            }
            else
            {
                tb.Text = "Add Ctrl/Alt/Shift/Win (or use F1-F24, Pause, ScrollLock)";
            }
        }
    }





    public class ConverterEnumLogLevel : IValueConverter
    {
        public object Convert(object? value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (value == null)
                return 0;
            return (int)((SimpleLogHelper.EnumLogLevel)value);
        }

        public object? ConvertBack(object? value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (value == null)
                return null;
            return (SimpleLogHelper.EnumLogLevel)(int.Parse(value.ToString() ?? "0"));
        }
    }
}
