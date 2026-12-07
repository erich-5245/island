using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Island.Core;

/// <summary>
/// 島本身不搶焦點、不能打字;要使用者輸入一行字時用這個:
/// 螢幕上方跳出深色小輸入框,Enter 確定、Esc 或點別的地方取消。
/// </summary>
public static class IslandInput
{
    /// <summary>顯示輸入框,回傳輸入的文字(已去頭尾空白);取消或空白回傳 null。</summary>
    /// <param name="hint">框裡的灰色提示,例如「新增待辦,按 Enter」。</param>
    /// <param name="maxLength">最多幾個字,0 = 不限。</param>
    /// <param name="helper">框下方的小字說明(例如可以怎麼寫),null = 不顯示。</param>
    public static string? Ask(string hint, int maxLength = 0, string? helper = null)
    {
        var w = new InputWindow(hint, maxLength, helper);
        w.ShowDialog();
        return string.IsNullOrWhiteSpace(w.Result) ? null : w.Result.Trim();
    }

    private sealed class InputWindow : Window
    {
        private readonly TextBox _box;
        private bool _closing;

        public string? Result { get; private set; }

        public InputWindow(string hintText, int maxLength, string? helper)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            SizeToContent = SizeToContent.Height;
            Width = 380;
            WindowStartupLocation = WindowStartupLocation.Manual;
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + 70;

            _box = new TextBox
            {
                FontSize = 14,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                MaxLength = maxLength,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var hint = new TextBlock { Text = hintText, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77)), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) };
            _box.TextChanged += (_, _) => hint.Visibility = _box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var stack = new StackPanel();
            stack.Children.Add(new Grid { Children = { hint, _box } });
            if (!string.IsNullOrEmpty(helper))
                stack.Children.Add(new TextBlock { Text = helper, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8E)), Margin = new Thickness(2, 8, 0, 0) });
            Content = new Border
            {
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 10, 14, 10),
                Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3C)),
                BorderThickness = new Thickness(1),
                Child = stack,
            };

            _box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Result = _box.Text; Close(); }
                else if (e.Key == Key.Escape) Close();
            };
            Closing += (_, _) => _closing = true;
            Deactivated += (_, _) => { if (IsLoaded && !_closing) Close(); };
            Loaded += (_, _) => { Activate(); _box.Focus(); Keyboard.Focus(_box); };
        }
    }
}
