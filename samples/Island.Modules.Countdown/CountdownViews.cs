using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.Core;

namespace Island.Modules.Countdown;

/// <summary>展開後的分頁:大大的天數 + 名稱 + 「在島上提示」按鈕。</summary>
internal sealed class CountdownView : StackPanel
{
    private readonly CountdownModule _module;
    private readonly TextBlock _days = new() { FontSize = 40, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _caption = new() { FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0)), HorizontalAlignment = HorizontalAlignment.Center };

    public CountdownView(CountdownModule module)
    {
        _module = module;
        VerticalAlignment = VerticalAlignment.Center;
        // 強調色跟著島的主題(專輯封面、Windows 主題色…)
        _days.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
        Children.Add(_days);
        Children.Add(_caption);

        var button = new Button { Content = "在島上提示一次", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 4, 12, 4) };
        button.SetResourceReference(StyleProperty, IslandTheme.SettingsButton);
        button.Click += (_, _) => _module.Announce();
        Children.Add(button);

        _module.Changed += (_, _) => Update();
        Update();
    }

    private void Update()
    {
        int d = _module.DaysLeft;
        _days.Text = d switch { > 0 => $"{d} 天", 0 => "今天", _ => $"+{-d} 天" };
        _caption.Text = $"{_module.Data.Title} · {_module.Data.Date:yyyy/MM/dd}";
    }
}

/// <summary>跳出提示的一排(高度約 34 DIP)。</summary>
internal sealed class CountdownRow : TextBlock
{
    public CountdownRow(CountdownModule module)
    {
        FontSize = 13;
        FontWeight = FontWeights.SemiBold;
        Foreground = Brushes.White;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        Text = module.Summary;
        module.Changed += (_, _) => Text = module.Summary;
    }
}

/// <summary>設定 →「倒數日」:名稱和日期。用 <see cref="IslandTheme"/> 的樣式鍵,外觀和其他設定頁一致。</summary>
internal sealed class CountdownSettingsView : StackPanel
{
    public CountdownSettingsView(CountdownModule module)
    {
        var title = new TextBox { Text = module.Data.Title, Margin = new Thickness(0, 4, 0, 12) };
        title.SetResourceReference(StyleProperty, IslandTheme.SettingsTextBox);
        var date = new TextBox { Text = module.Data.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Margin = new Thickness(0, 4, 0, 12) };
        date.SetResourceReference(StyleProperty, IslandTheme.SettingsTextBox);
        var status = new TextBlock();
        status.SetResourceReference(StyleProperty, IslandTheme.SettingsCaptionText);

        Children.Add(Label("名稱"));
        Children.Add(title);
        Children.Add(Label("日期(例如 2027-01-01)"));
        Children.Add(date);

        var save = new Button { Content = "儲存", HorizontalAlignment = HorizontalAlignment.Left };
        save.SetResourceReference(StyleProperty, IslandTheme.SettingsAccentButton);
        save.Click += (_, _) =>
        {
            if (!DateOnly.TryParseExact(date.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                status.Text = "日期格式不對,請寫成 2027-01-01";
                return;
            }
            module.Update(title.Text, d);
            status.Text = $"已儲存:{module.Summary}";
        };
        Children.Add(save);
        status.Margin = new Thickness(0, 8, 0, 0);
        Children.Add(status);

        static TextBlock Label(string text)
        {
            var t = new TextBlock { Text = text };
            t.SetResourceReference(StyleProperty, IslandTheme.SettingsTitleText);
            return t;
        }
    }
}
