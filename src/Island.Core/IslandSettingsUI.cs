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

    /// <summary>
    /// 快捷鍵卡片:點輸入框後直接按下組合鍵;「停用」清掉。
    /// apply 收到新的組合(停用時是 "")並回傳是否成功(例如 <see cref="IslandHotkey.Set"/>),失敗時顯示被佔用。
    /// </summary>
    public static Border HotkeyCard(string title, string? caption, string? current, Func<string, bool> apply)
    {
        string value = current ?? "";
        var box = new TextBox { Text = Show(value), IsReadOnly = true, Width = 170, TextAlignment = TextAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand };
        box.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsTextBox);
        var status = Caption("");
        box.GotKeyboardFocus += (_, _) => box.Text = "請按下組合鍵…";
        box.LostKeyboardFocus += (_, _) => box.Text = Show(value);
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            var text = IslandHotkey.Format(System.Windows.Input.Keyboard.Modifiers, key);
            if (text is null) return;   // 還在按修飾鍵
            if (apply(text))
            {
                value = text;
                status.Text = $"已設定為 {text}。";
            }
            else
            {
                apply(value);   // 換回原本的
                status.Text = $"{text} 已經被其他程式使用,換一組試試。";
            }
            box.Text = Show(value);
            System.Windows.Input.Keyboard.ClearFocus();
        };
        var clear = Button("停用", () =>
        {
            apply("");
            value = "";
            box.Text = Show(value);
            status.Text = "快捷鍵已停用。";
        });
        clear.Margin = new Thickness(8, 0, 0, 0);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { box, clear } };

        var card = Card(title, caption, row);
        ((Panel)((Grid)card.Child).Children[0]).Children.Add(status);
        return card;

        static string Show(string v) => v.Length == 0 ? "(未設定)" : v;
    }

    /// <summary>
    /// 「進階」的展開狀態存在哪裡(外殼設定:存進 Island 的設定檔)。key = 哪一頁的進階。
    /// 沒設定時只記在記憶體裡。
    /// </summary>
    public static Func<string, bool>? AdvancedIsOpen { get; set; }
    /// <summary>見 <see cref="AdvancedIsOpen"/>。</summary>
    public static Action<string, bool>? AdvancedSetOpen { get; set; }
    private static readonly HashSet<string> OpenFallback = [];

    /// <summary>
    /// 收合的「進階」區塊:平常只有一列「進階 ˅(N 項)」,點了展開裡面的卡片。
    /// key 用來記住每一頁的展開狀態(例如 "bluetooth"),下次打開設定還是一樣。
    /// </summary>
    public static FrameworkElement Advanced(string key, params UIElement[] items)
    {
        var body = new StackPanel();
        foreach (var item in items) body.Children.Add(item);

        bool open = AdvancedIsOpen?.Invoke(key) ?? OpenFallback.Contains(key);
        var arrow = new TextBlock
        {
            Text = "\uE70D",
            FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 1, 0, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        var label = new TextBlock { Text = "進階", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var count = Caption($"{items.Count(i => i is not TextBlock)} 項");
        count.Margin = new Thickness(8, 0, 0, 0);
        count.VerticalAlignment = VerticalAlignment.Center;
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Background = System.Windows.Media.Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
            Margin = new Thickness(2, 14, 0, 8),
            Children = { label, arrow, count },
            ToolTip = "顯示 / 收起比較少用到的設定",
            Focusable = true,
            FocusVisualStyle = null,
        };
        System.Windows.Automation.AutomationProperties.SetName(head, "進階");
        label.Foreground = arrow.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB8, 0xB8));

        void Apply()
        {
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            arrow.RenderTransform = new System.Windows.Media.RotateTransform(open ? 180 : 0);
            count.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        }
        bool pressed = false;   // 要在標題上按下又放開才算(從別處拖過來放開不算)
        head.MouseLeftButtonDown += (_, e) => { pressed = true; e.Handled = true; head.Focus(); };
        head.MouseLeave += (_, _) => pressed = false;
        head.MouseLeftButtonUp += (_, _) =>
        {
            if (!pressed) return;
            pressed = false;
            Toggle();
        };
        head.KeyDown += (_, e) =>
        {
            if (e.Key is System.Windows.Input.Key.Space or System.Windows.Input.Key.Enter) { e.Handled = true; Toggle(); }
        };
        void Toggle()
        {
            open = !open;
            if (AdvancedSetOpen is { } set) set(key, open);
            else if (open) OpenFallback.Add(key);
            else OpenFallback.Remove(key);
            Apply();
            if (open) head.Dispatcher.BeginInvoke(() => body.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        Apply();
        return new StackPanel { Children = { head, body } };
    }

    /// <summary>一段的小標題(合併頁裡每個模組前面、或一頁裡分段)。</summary>
    public static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB8, 0xB8)),
        Margin = new Thickness(2, 14, 0, 8),
    };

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
