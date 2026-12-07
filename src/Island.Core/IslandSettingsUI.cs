using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Island.Core;

/// <summary>
/// 模組設定頁(<see cref="IIslandSettingsPage"/>)常用的元件,外觀和 Island 自己的設定頁一致。
/// </summary>
public static class IslandSettingsUI
{
    /// <summary>灰色說明文字。</summary>
    public static TextBlock Caption(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsCaptionText);
        return t;
    }

    /// <summary>標題文字。</summary>
    public static TextBlock Title(string text)
    {
        var t = new TextBlock { Text = text };
        t.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsTitleText);
        return t;
    }

    /// <summary>按鈕;accent = 強調色的主要按鈕。</summary>
    public static Button Button(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text };
        b.SetResourceReference(FrameworkElement.StyleProperty, accent ? IslandTheme.SettingsAccentButton : IslandTheme.SettingsButton);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>
    /// 一張卡片:左邊標題 + 說明,右邊控制項(control 為 null 就只有文字)。
    /// stacked = 控制項放在文字下方(適合輸入框、一排按鈕)。
    /// </summary>
    public static Border Card(string title, string? caption = null, FrameworkElement? control = null, bool stacked = false)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Title(title));
        if (!string.IsNullOrEmpty(caption)) text.Children.Add(Caption(caption));

        FrameworkElement content = text;
        if (control is not null && stacked)
        {
            control.Margin = new Thickness(0, 10, 0, 0);
            content = new StackPanel { Children = { text, control } };
        }
        else if (control is not null)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            control.Margin = new Thickness(16, 0, 0, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            grid.Children.Add(text);
            grid.Children.Add(control);
            content = grid;
        }

        var card = new Border { Child = content };
        card.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsCard);
        return card;
    }

    /// <summary>開關卡片。</summary>
    public static Border ToggleCard(string title, string? caption, bool value, Action<bool> changed)
    {
        var toggle = new CheckBox { IsChecked = value };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsToggle);
        toggle.Checked += (_, _) => changed(true);
        toggle.Unchecked += (_, _) => changed(false);
        return Card(title, caption, toggle);
    }
}

/// <summary>模組自己的設定檔:存成 JSON(camelCase、縮排)。讀不到或壞掉時回傳預設值,不丟例外。</summary>
public static class IslandJson
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static T Load<T>(string path) where T : new()
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch { }
        return new T();
    }

    /// <summary>寫入(先寫暫存檔再取代,寫到一半當掉也不會留下壞檔)。成功回傳 true。</summary>
    public static bool Save<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch { return false; }
    }
}
