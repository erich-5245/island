using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Island.App.Infrastructure;
using System.Windows.Input;
using Island.App.Interop;
using Island.App.Modules;
using Island.Core;

namespace Island.App.Settings;

/// <summary>
/// 設定視窗。大部分開關立即生效並存檔;尺寸、模組開關等需要重新建立視窗的項目,
/// 底部會出現「重新啟動 Island」。模組可以透過 <see cref="IIslandSettingsPage"/> 加自己的頁面。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly IslandSettings _settings;
    private readonly MainWindow _main;
    private readonly IReadOnlyList<IIslandModule> _modules;
    /// <summary>左邊選單的一項。Group = 上面的灰色小標題;InNav = false 的頁面(歡迎)只能用 Navigate 打開。</summary>
    private sealed record PageDef(string Group, string Title, Func<UIElement> Build, bool InNav = true);

    private readonly List<PageDef> _pages = [];
    /// <summary>舊的頁名 → 新的頁 + 要捲到的那一段(例如「藍牙」→「裝置與提示」的藍牙段)。</summary>
    private readonly Dictionary<string, (string Page, string? Anchor)> _aliases = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>目前這頁可以捲過去的段落(段落名 → 元件)。</summary>
    private readonly Dictionary<string, FrameworkElement> _anchors = [];
    private readonly IIslandSettingsPage? _updatePage;
    /// <summary>目前這頁放進來的模組設定畫面。模組會把畫面存在欄位裡,換頁 / 關視窗時要從頁面拆下來,才不會連帶抓住整個視窗。</summary>
    private readonly List<UIElement> _moduleViews = [];
    /// <summary>「預覽」為關掉的模組暫時建的實例,收起 / 換頁 / 關視窗時釋放。</summary>
    private readonly List<IDisposable> _temporary = [];

    // 頁面預覽的 owner:設定改了用 IslandPreview.Invalidate / Refresh 通知
    internal readonly object GeneralOwner = new();
    internal readonly object AppearanceOwner = new();
    internal readonly object ArrangeOwner = new();

    /// <summary>「功能」組固定的順序(模組代號)。</summary>
    private static readonly string[] FeatureOrder = ["media", "clock", "timer", "reminder", "calendar", "weather", "links", "shelf", "notify"];
    /// <summary>合併成「裝置與提示」的模組。</summary>
    private static readonly string[] DeviceOrder = ["bluetooth", "network", "mic", "downloads"];
    private const string DevicesTitle = "裝置與提示";
    private const string AboutSection = "關於與更新";

    internal SettingsWindow(IslandSettings settings, MainWindow main, IReadOnlyList<IIslandModule> modules, string? startPage = null)
    {
        _settings = settings;
        _main = main;
        _modules = modules;
        InitializeComponent();

        // 固定頁首的右邊跟底下卡片對齊(底下有捲軸時要讓出捲軸的寬度)
        void AlignHead()
        {
            double bar = Scroller.ActualWidth - Scroller.ViewportWidth;
            if (bar < 0 || double.IsNaN(bar)) bar = 0;
            var m = PageHead.Margin;
            double right = 20 + bar;   // bar = 捲軸 + 內距 10
            if (Math.Abs(m.Right - right) > 0.5) PageHead.Margin = new Thickness(m.Left, m.Top, right, m.Bottom);
        }
        Scroller.ScrollChanged += (_, _) => AlignHead();
        Scroller.SizeChanged += (_, _) => AlignHead();

        // 預覽用目前的島尺寸;「進階」的展開狀態存進設定檔。
        // 這兩個是靜態的掛鉤,只抓設定物件(活得跟 App 一樣久),不抓這個視窗,關掉後視窗才能被回收。
        var s = settings;
        IslandPreview.Metrics = () => new IslandPreviewMetrics(
            s.CollapsedWidth, s.CollapsedHeight, s.PeekWidth,
            s.ExpandedWidth, s.ExpandedHeight, s.Theme.Roundness,
            s.HideWhenIdle && s.ShowNotch,
            s.Theme.ShowBorder, s.TopOffset, s.Theme.FontFamily);
        IslandSettingsUI.AdvancedIsOpen = key => s.OpenAdvanced.Any(k => Same(k, key));
        IslandSettingsUI.AdvancedSetOpen = (key, open) =>
        {
            s.OpenAdvanced.RemoveAll(k => Same(k, key));
            if (open) s.OpenAdvanced.Add(key);
            s.Save();
        };

        var pages = modules.OfType<IIslandSettingsPage>().ToList();
        IIslandSettingsPage? ById(string id) => pages.FirstOrDefault(p => p is IIslandModule m && Same(m.Id, id));
        bool Known(IIslandSettingsPage p) => p is IIslandModule m && (FeatureOrder.Any(x => Same(x, m.Id)) || DeviceOrder.Any(x => Same(x, m.Id)) || Same(m.Id, "update"));

        _updatePage = ById("update");

        _pages.Add(new("Island", "一般", BuildGeneral));
        _pages.Add(new("Island", "外觀", BuildAppearance));
        _pages.Add(new("Island", "排列與模組", BuildArrange));
        _pages.Add(new("", "歡迎", BuildWelcome, InNav: false));
        foreach (var id in FeatureOrder)
            if (ById(id) is { } page) _pages.Add(new("功能", page.SettingsTitle, () => ModulePage(page)));
        var devices = DeviceOrder.Select(ById).OfType<IIslandSettingsPage>().ToList();
        if (devices.Count > 0)
        {
            _pages.Add(new("其他", DevicesTitle, () => DevicesPage(devices)));
            foreach (var d in devices) _aliases[d.SettingsTitle] = (DevicesTitle, d.SettingsTitle);
        }
        foreach (var page in pages.Where(p => !Known(p)))   // 外掛或之後新增、還沒分組的模組
            if (_pages.All(x => x.Title != page.SettingsTitle)) _pages.Add(new("其他", page.SettingsTitle, () => ModulePage(page)));

        if (_updatePage is not null) _aliases[_updatePage.SettingsTitle] = ("一般", AboutSection);
        _aliases["外觀與位置"] = ("外觀", null);
        _aliases["主題"] = ("外觀", "主題");
        _aliases["即時狀態"] = ("排列與模組", null);
        _aliases["模組"] = ("排列與模組", "模組");

        string? group = null;
        foreach (var page in _pages.Where(p => p.InNav))
        {
            if (page.Group != group)
            {
                group = page.Group;
                Nav.Children.Add(new TextBlock
                {
                    Text = group,
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("Settings.Secondary"),
                    Margin = new Thickness(12, Nav.Children.Count > 1 ? 14 : 0, 0, 4),
                });
            }
            var item = new RadioButton { Content = page.Title, GroupName = "Nav", Style = (Style)FindResource("Settings.NavItem") };
            var title = page.Title;
            item.Checked += (_, _) => Show(title);
            Nav.Children.Add(item);
        }
        Navigate(startPage ?? "一般");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 深色標題列(Windows 11)
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    /// <summary>切到某一頁(左邊的選單也跟著選起來)。舊的頁名(「藍牙」「主題」…)會轉到合併後的新頁,並捲到那一段。</summary>
    internal void Navigate(string title)
    {
        string? anchor = null;
        if (_aliases.TryGetValue(title, out var alias)) (title, anchor) = alias;
        var page = _pages.FirstOrDefault(p => Same(p.Title, title)) ?? _pages.First(p => p.Title == "一般");
        var items = Nav.Children.OfType<RadioButton>().ToList();
        var item = items.FirstOrDefault(r => (string)r.Content == page.Title);
        if (item is null)
        {
            foreach (var r in items) r.IsChecked = false;   // 歡迎頁不在選單上
            Show(page.Title);
        }
        else if (item.IsChecked == true) Show(page.Title);
        else item.IsChecked = true;
        // 選單在下面看不到時捲過去(視窗剛開時還沒排版,等排完再捲)
        if (item is not null) Dispatcher.BeginInvoke(() => item.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        // 等版面(含預覽的高度)都排好再捲;視窗剛建立還沒顯示時,ContextIdle 會等到顯示之後
        if (anchor is not null) Dispatcher.BeginInvoke(() => ScrollToAnchor(anchor), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void ScrollToAnchor(string anchor)
    {
        if (!_anchors.TryGetValue(anchor, out var target) || !target.IsVisible) return;
        try
        {
            Page.UpdateLayout();
            var y = target.TranslatePoint(new Point(0, 0), Page).Y;
            Scroller.ScrollToVerticalOffset(Math.Max(0, y - 6));
        }
        catch (InvalidOperationException) { }
    }

    private void Show(string title, bool keepScroll = false)
    {
        var page = _pages.First(p => p.Title == title);
        double offset = Scroller.VerticalOffset;
        ReleasePage();
        PageHead.Children.Add(Heading(title));
        var body = page.Build();
        // 頁首的預覽搬到固定區,底下捲動時還看得到
        if (LeadPreview(body) is { } lead)
        {
            lead.Parent.Children.Remove(lead.Preview);
            lead.Preview.Margin = new Thickness(0, 0, 0, 2);
            PageHead.Children.Add(lead.Preview);
        }
        Page.Children.Add(body);
        if (keepScroll) Dispatcher.BeginInvoke(() => Scroller.ScrollToVerticalOffset(offset), System.Windows.Threading.DispatcherPriority.Loaded);
        else Scroller.ScrollToTop();
    }

    /// <summary>拆掉目前這頁:模組的畫面從頁面拿下來、暫建的模組釋放。</summary>
    private void ReleasePage()
    {
        foreach (var view in _moduleViews)
            if (view is FrameworkElement { Parent: Panel parent }) parent.Children.Remove(view);
        _moduleViews.Clear();
        foreach (var t in _temporary)
        {
            try { t.Dispose(); } catch { }
        }
        _temporary.Clear();
        _anchors.Clear();
        Page.Children.Clear();
        PageHead.Children.Clear();
    }

    /// <summary>頁面最前面的預覽(可能包在幾層 StackPanel 裡);時間頁自己的預覽卡用 Tag 標記。</summary>
    private static (Panel Parent, FrameworkElement Preview)? LeadPreview(UIElement root)
    {
        var e = root;
        for (int depth = 0; depth < 4 && e is Panel panel && panel.Children.Count > 0; depth++)
        {
            var first = panel.Children[0];
            if (first is IslandPreview or FrameworkElement { Tag: "island-preview" }) return (panel, (FrameworkElement)first);
            e = first;
        }
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        ReleasePage();
        base.OnClosed(e);
    }

    /// <summary>可以捲過去的段落標題。</summary>
    private TextBlock Anchor(string name, string? text = null)
    {
        var t = Section(text ?? name);
        _anchors[name] = t;
        return t;
    }

    private UIElement SafeBuild(IIslandSettingsPage page)
    {
        try
        {
            var view = page.CreateSettingsView();
            _moduleViews.Add(view);
            return view;
        }
        catch (Exception ex)
        {
            Log.Write($"設定頁建立失敗 {page.SettingsTitle}:{ex.Message}");
            return Caption("這一頁暫時無法顯示。");
        }
    }

    /// <summary>模組的預覽(模組有做的話)。</summary>
    private static IslandPreview? PreviewOf(object module, string? title = "預覽") =>
        module is IIslandSettingsPreview p ? new IslandPreview(p.CreatePreviewStages, module, title) : null;

    /// <summary>一個模組一頁:上面預覽,下面模組自己的設定。</summary>
    private UIElement ModulePage(IIslandSettingsPage page)
    {
        var p = new StackPanel();
        if (PreviewOf(page) is { } preview) p.Children.Add(preview);
        p.Children.Add(SafeBuild(page));
        return p;
    }

    /// <summary>「裝置與提示」:幾個模組疊在一頁,每段有小標題、自己的預覽。</summary>
    private UIElement DevicesPage(IReadOnlyList<IIslandSettingsPage> pages)
    {
        var p = new StackPanel();
        p.Children.Add(Caption("設定一次就很少再動的提示,集中在這一頁。"));
        foreach (var page in pages)
        {
            var head = Anchor(page.SettingsTitle);
            head.FontSize = 15;
            head.Foreground = Brushes.White;
            head.Margin = new Thickness(2, 22, 0, 10);
            p.Children.Add(head);
            if (PreviewOf(page) is { } preview) p.Children.Add(preview);
            p.Children.Add(SafeBuild(page));
        }
        return p;
    }

    // ── 一般 ────────────────────────────────────────────

    private UIElement BuildGeneral()
    {
        var p = new StackPanel();
        p.Children.Add(new IslandPreview(GeneralStages, GeneralOwner));
        p.Children.Add(ToggleCard("開機時啟動", "登入 Windows 後自動執行(不需要系統管理員權限)。",
            AutoStart.IsEnabled, on =>
            {
                try { AutoStart.Set(on); } catch (Exception ex) { Log.Write($"設定開機自動啟動失敗:{ex.Message}"); }
            }));
        p.Children.Add(ToggleCard("閒置時隱藏", "平常完全隱藏,滑鼠移到螢幕上緣中間才出現。關閉後平常顯示只有時間的小膠囊。",
            _settings.HideWhenIdle, on => { _settings.HideWhenIdle = on; Save(); _main.ApplySettingsLive(); IslandPreview.Invalidate(GeneralOwner); }));
        p.Children.Add(HotkeyCard());
        p.Children.Add(ToggleCard("全螢幕時隱藏", "看影片、玩遊戲、簡報全螢幕時自動隱藏。",
            _settings.HideInFullscreen, on => { _settings.HideInFullscreen = on; Save(); _main.ApplySettingsLive(); }));

        // 進階
        var bundleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var exportAll = new Button { Content = "匯出設定…", Style = (Style)FindResource(IslandTheme.SettingsButton) };
        exportAll.Click += (_, _) => ExportSettings();
        var importAll = new Button { Content = "匯入設定…", Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource(IslandTheme.SettingsButton) };
        importAll.Click += (_, _) => ImportSettings();
        bundleRow.Children.Add(exportAll);
        bundleRow.Children.Add(importAll);
        p.Children.Add(IslandSettingsUI.Advanced("general",
            ToggleCard("隱藏時顯示小瀏海", "島隱藏時,螢幕上緣中間留一小段黑色的瀏海,提醒滑鼠往哪裡推。",
                _settings.ShowNotch, on => { _settings.ShowNotch = on; Save(); _main.ApplySettingsLive(); IslandPreview.Invalidate(GeneralOwner); }),
            TaskbarCard(),
            ToggleCard("切歌時顯示", "換歌時膠囊出現約 3 秒,顯示封面和歌名。",
                _settings.AnnounceActivity, on => { _settings.AnnounceActivity = on; Save(); }),
            ToggleCard("音量亮度提示", "調音量或亮度時顯示長條。",
                _settings.ShowOsd, on => { _settings.ShowOsd = on; Save(); }),
            ToggleCard("Ctrl+Alt+1…9 切換捷徑", "不用打開島,按 Ctrl+Alt+數字直接切到第幾個捷徑(順序在設定 →「捷徑」調整)。",
                _settings.NumberHotkeys, on => { _settings.NumberHotkeys = on; Save(); _main.ApplyNumberHotkeys(); }),
            Card("匯出 / 匯入設定", "所有設定、主題、捷徑、待辦、各模組選項存成一個檔案,換電腦時匯入就好。不包含 Shelf 清單和私人日曆網址。匯入後 Island 會重新啟動。", bundleRow)));

        // 關於與更新(原本的「更新」頁)
        p.Children.Add(Anchor(AboutSection));
        if (_updatePage is not null)
        {
            if (PreviewOf(_updatePage) is { } updatePreview) p.Children.Add(updatePreview);
            p.Children.Add(SafeBuild(_updatePage));
        }
        p.Children.Add(Card("重看導覽", "第一次打開時的三步驟介紹:怎麼叫出島、選天氣城市、挑主題。",
            IslandSettingsUI.Button("打開導覽", () => Navigate("歡迎"))));

        return p;
    }

    /// <summary>「一般」的預覽:平常的樣子 → 滑鼠推上去 → 點一下展開。</summary>
    private IReadOnlyList<PreviewStage> GeneralStages()
    {
        var stages = new List<PreviewStage>();
        if (_settings.HideWhenIdle)
            stages.Add(new() { Shape = PreviewShape.Hidden, Caption = _settings.ShowNotch ? "平常藏起來,上緣只留一小段瀏海" : "平常完全藏起來,不擋畫面", Seconds = 2 });
        else
            stages.Add(new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Caption = "平常是只有時間的小膠囊", Seconds = 2 });
        stages.Add(new()
        {
            Shape = PreviewShape.Peek,
            Center = () => IslandPreview.Row(10, IslandPreview.Text("12月28日 週一", 12.5, dim: true), IslandPreview.Text("14:30", 13, bold: true)),
            Caption = "滑鼠推到螢幕上緣中間,島就滑下來",
            Seconds = 2.2,
        });
        stages.Add(new()
        {
            Shape = PreviewShape.Expanded,
            Center = () => IslandPreview.Panel("時間", IslandPreview.Column(2, IslandPreview.Text("14:30", 34, bold: true), IslandPreview.Text("12月28日 週一", 13, dim: true)), "時間", "天氣", "播放", "Shelf"),
            Caption = "點一下固定展開,點別的地方就收起來",
        });
        return stages;
    }

    // ── 外觀 ────────────────────────────────────────────

    private UIElement BuildAppearance()
    {
        var p = new StackPanel();
        p.Children.Add(new IslandPreview(AppearanceStages, AppearanceOwner));

        // 螢幕
        var choices = new StackPanel();
        AddChoice(choices, "跟著 Windows 主螢幕", "primary");
        var monitors = MonitorInfo.GetAll();
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var label = $"螢幕 {i + 1} · {m.Bounds.Width}×{m.Bounds.Height}{(m.IsPrimary ? " · 目前的主螢幕" : "")}";
            AddChoice(choices, label, m.DeviceName);
        }
        p.Children.Add(Card("顯示在哪個螢幕", "選「跟著主螢幕」時,外接螢幕拔掉會自動移到筆電螢幕。", choices, stacked: true));
        p.Children.Add(SliderCard("與螢幕頂端的距離", "", 0, 40, 1, _settings.TopOffset, "px",
            v => { _settings.TopOffset = v; SaveAndApply(); IslandPreview.Refresh(AppearanceOwner); }));

        foreach (var e in ThemeMain()) p.Children.Add(e);

        var advanced = new List<UIElement>
        {
            Section("大小(拖動時立即套用)"),
            SliderCard("平常的膠囊寬度", "閒置時(不隱藏)只有時間的膠囊。", 120, 320, 10, _settings.CollapsedWidth, "",
                v => { _settings.CollapsedWidth = v; SizeChanged(); }),
            SliderCard("膠囊高度", "", 28, 48, 1, _settings.CollapsedHeight, "",
                v => { _settings.CollapsedHeight = v; SizeChanged(); }),
            SliderCard("滑鼠移過去時的寬度", "一排字(或音樂、計時)的長條。", 240, 480, 10, _settings.PeekWidth, "",
                v => { _settings.PeekWidth = v; SizeChanged(); }),
            SliderCard("展開寬度", "", 320, 600, 10, _settings.ExpandedWidth, "",
                v => { _settings.ExpandedWidth = v; SizeChanged(); }),
            SliderCard("展開高度", "", 150, 320, 5, _settings.ExpandedHeight, "",
                v => { _settings.ExpandedHeight = v; SizeChanged(); }),
        };
        advanced.AddRange(ThemeAdvanced());
        advanced.Add(Section("效能"));
        advanced.Add(ToggleCard("軟體算圖", "省記憶體(約少一半)。如果動畫不夠順可以關掉改用 GPU。重新啟動後套用。",
            _settings.SoftwareRendering, on => { _settings.SoftwareRendering = on; Save(); NeedRestart(); }));
        p.Children.Add(IslandSettingsUI.Advanced("appearance", [.. advanced]));
        return p;

        void SizeChanged()
        {
            SaveAndApply();
            IslandPreview.Refresh(AppearanceOwner);
        }

        void AddChoice(StackPanel panel, string label, string value)
        {
            var rb = new RadioButton
            {
                Content = label,
                GroupName = "Display",
                Style = (Style)FindResource("Settings.Choice"),
                IsChecked = string.Equals(_settings.Display, value, StringComparison.OrdinalIgnoreCase),
            };
            rb.Checked += (_, _) =>
            {
                _settings.Display = value;
                Save();
                _main.ApplySettingsLive();
            };
            panel.Children.Add(rb);
        }
    }

    /// <summary>「外觀」的預覽:島的三種大小,跟著滑桿和主題即時變。</summary>
    private static IReadOnlyList<PreviewStage> AppearanceStages() =>
    [
        new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Caption = "平常的膠囊", Seconds = 1.8 },
        new()
        {
            Shape = PreviewShape.Peek,
            Center = () => IslandPreview.Row(8, IslandPreview.Art(20, Color.FromRgb(0x6A, 0x5A, 0xCD), Color.FromRgb(0xE0, 0x7A, 0x9A)), IslandPreview.Text("Sample Song", 13), IslandPreview.Bars()),
            Right = () => IslandPreview.Glyph("\uE916", 13, accent: true),
            Caption = "滑鼠移過去時變長的一排,旁邊是小圓",
            Seconds = 2,
        },
        new()
        {
            Shape = PreviewShape.Expanded,
            Center = () => IslandPreview.Panel("播放", IslandPreview.Row(12,
                IslandPreview.Art(64, Color.FromRgb(0x6A, 0x5A, 0xCD), Color.FromRgb(0xE0, 0x7A, 0x9A)),
                IslandPreview.Column(6, IslandPreview.Text("Sample Song", 15, bold: true), IslandPreview.Text("Island", 12, dim: true), IslandPreview.Progress(0.4, 150))), "時間", "播放", "Shelf"),
            Caption = "點一下展開的面板;顏色、圓角、大小改了這裡馬上跟著變",
        },
    ];

    // ── 排列與模組 ──────────────────────────────────────

    private UIElement BuildArrange()
    {
        var page = new StackPanel();
        page.Children.Add(new IslandPreview(ArrangeStages, ArrangeOwner));

        // 即時狀態的順序
        page.Children.Add(Anchor("即時狀態"));
        page.Children.Add(Caption("滑鼠移到島上時,排最前面而且正在進行的(例如正在播放)會放在中間長條,其他有東西可看的依序放進兩側小圓(最多兩個)。按住一列上下拖曳就能調整順序。"));
        page.Children.Add(new Border { Height = 10 });
        var live = new StackPanel();
        page.Children.Add(live);
        var candidates = _modules.Where(m => m is IIslandCompact or IIslandActivity && m.Id is not "osd").ToList();
        var order = _settings.LiveOrder
            .Where(id => candidates.Any(m => Same(m.Id, id)))
            .Concat(candidates.Select(m => m.Id).Where(id => !_settings.LiveOrder.Any(x => Same(x, id))))
            .ToList();

        var cards = new List<FrameworkElement>();
        var p = live;
        var ranks = new List<TextBlock>();
        for (int i = 0; i < order.Count; i++)
        {
            var id = order[i];
            var module = candidates.First(m => Same(m.Id, id));

            var row = new DockPanel();
            var rank = new TextBlock
            {
                Text = (i + 1).ToString(),
                Width = 22,
                FontSize = 13,
                Foreground = (Brush)FindResource("Settings.Secondary"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(rank, Dock.Left);
            row.Children.Add(rank);
            ranks.Add(rank);

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(controls, Dock.Right);
            if (module is IIslandCompact compact && !string.IsNullOrEmpty(compact.CompactActionLabel))
            {
                // 點小圓:打開分頁 / 直接執行
                var action = new ComboBox { Width = 150, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "點小圓時" };
                action.Items.Add(new ComboBoxItem { Content = "點了打開分頁", Tag = CircleActions.Tab });
                action.Items.Add(new ComboBoxItem { Content = "點了" + compact.CompactActionLabel, Tag = CircleActions.Action });
                action.SelectedIndex = CircleActions.UseAction(_settings.CircleActions, id, compact) ? 1 : 0;
                action.SelectionChanged += (_, _) =>
                {
                    if (action.SelectedItem is not ComboBoxItem { Tag: string choice }) return;
                    foreach (var key in _settings.CircleActions.Keys.Where(k => Same(k, id)).ToList()) _settings.CircleActions.Remove(key);
                    _settings.CircleActions[id] = choice;
                    Save();
                };
                controls.Children.Add(action);
            }
            if (module is IIslandCompact)
            {
                controls.Children.Add(new TextBlock
                {
                    Text = "小圓",
                    FontSize = 12,
                    Foreground = (Brush)FindResource("Settings.Secondary"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(16, 0, 8, 0),
                });
                controls.Children.Add(Toggle(!_settings.LiveHidden.Any(x => Same(x, id)), on =>
                {
                    _settings.LiveHidden.RemoveAll(x => Same(x, id));
                    if (!on) _settings.LiveHidden.Add(id);
                    Save();
                    IslandPreview.Refresh(ArrangeOwner);
                }));
            }
            controls.Children.Add(IslandDragReorder.Handle());
            row.Children.Add(controls);
            row.Children.Add(new TextBlock { Text = module.Title, Style = (Style)FindResource(IslandTheme.SettingsTitleText), VerticalAlignment = VerticalAlignment.Center });

            var card = new Border { Style = (Style)FindResource(IslandTheme.SettingsCard), Child = row, Padding = new Thickness(14, 8, 14, 8), MinHeight = 50 };
            cards.Add(card);
            p.Children.Add(card);
        }

        // 按住卡片上下拖曳排序;放開就存
        _ = new IslandDragReorder(p, cards, (from, to) =>
        {
            var id = order[from];
            order.RemoveAt(from);
            order.Insert(to, id);
            var rank = ranks[from];
            ranks.RemoveAt(from);
            ranks.Insert(to, rank);
            for (int i = 0; i < ranks.Count; i++) ranks[i].Text = (i + 1).ToString();
            _settings.LiveOrder = order.ToList();
            Save();
            IslandPreview.Refresh(ArrangeOwner);
        });

        // 模組(= 分頁順序)
        page.Children.Add(Anchor("模組"));
        page.Children.Add(Caption("這裡的順序就是島上分頁的順序:按住一列上下拖曳就能調整,馬上套用。關掉的模組不會載入(也不會佔分頁),開關要重新啟動後套用。按「預覽」可以先看它在島上長什麼樣子。"));
        page.Children.Add(new Border { Height = 10 });
        var list = new StackPanel();
        page.Children.Add(list);
        BuildModuleList(list);

        // 進階:外掛(有外掛沒載入時,錯誤直接顯示在外面,不藏起來)
        var plugin = new List<UIElement> { Caption("把別人做的模組(整個資料夾)放進外掛資料夾,重新啟動 Island 就會出現在上面。只安裝你信任的外掛:它和 Island 有一樣的權限。") };
        var problems = new List<UIElement>();
        foreach (var problem in ModuleLoader.Problems)
        {
            var text = new StackPanel();
            var head = new TextBlock { Text = $"沒有載入:{problem.File}", Style = (Style)FindResource(IslandTheme.SettingsTitleText) };
            head.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x8A));
            text.Children.Add(head);
            text.Children.Add(new TextBlock { Text = problem.Message, Style = (Style)FindResource(IslandTheme.SettingsCaptionText), TextWrapping = TextWrapping.Wrap });
            problems.Add(new Border { Style = (Style)FindResource(IslandTheme.SettingsCard), Child = text, Padding = new Thickness(14, 10, 14, 10) });
        }
        if (problems.Count > 0)
        {
            page.Children.Add(Section("有外掛沒有載入"));
            foreach (var e in problems) page.Children.Add(e);
        }
        var open = new Button { Content = "打開外掛資料夾", Style = (Style)FindResource(IslandTheme.SettingsButton) };
        open.Click += (_, _) =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(ModuleLoader.PluginDirectory);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{ModuleLoader.PluginDirectory}\"") { UseShellExecute = true });
            }
            catch (Exception ex) { IslandDialog.Show(this, $"打不開外掛資料夾:{ex.Message}"); }
        };
        plugin.Add(Card("外掛資料夾", "放外掛的地方。", open));
        page.Children.Add(IslandSettingsUI.Advanced("modules", [.. plugin]));
        return page;
    }

    private void BuildModuleList(StackPanel p)
    {
        // 跟載入模組時一樣的排序(設定裡的順序,沒列到的照代號),畫面上看到的就是分頁的順序
        var modules = ModuleLoader.Discovered.OrderBy(d => OrderIndex(d.Id)).ThenBy(d => d.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var ids = modules.Select(d => d.Id).ToList();
        var cards = new List<FrameworkElement>();
        foreach (var d in modules)
        {
            var (id, defaultOn) = (d.Id, d.DefaultOn);
            bool enabled = ModuleLoader.IsEnabled(_settings, id, defaultOn);
            var caption = d.PluginFile is null ? id : $"外掛 · {id} · {System.IO.Path.GetRelativePath(ModuleLoader.PluginDirectory, d.PluginFile)}";
            if (!defaultOn) caption += " · 預設關閉";

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            var host = new Border { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
            if (typeof(IIslandSettingsPreview).IsAssignableFrom(d.ModuleType))
            {
                var look = new Button { Content = "預覽", Margin = new Thickness(0, 0, 12, 0), Style = (Style)FindResource(IslandTheme.SettingsButton), ToolTip = "看它在島上長什麼樣子" };
                look.Click += (_, _) =>
                {
                    if (host.Visibility == Visibility.Visible)
                    {
                        if (host.Tag is IDisposable temp) ReleaseTemporary(temp);
                        host.Tag = null;
                        host.Child = null;   // Unloaded:停掉動畫
                        host.Visibility = Visibility.Collapsed;
                        look.Content = "預覽";
                        return;
                    }
                    if (LookPreview(d, out var temporary) is not { } preview) return;
                    host.Tag = temporary;
                    host.Child = preview;
                    host.Visibility = Visibility.Visible;
                    look.Content = "收起";
                };
                controls.Children.Add(look);
            }
            controls.Children.Add(Toggle(enabled, on =>
            {
                ModuleLoader.SetEnabled(_settings, id, defaultOn, on);
                Save();
                NeedRestart();
            }));
            controls.Children.Add(IslandDragReorder.Handle());

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = d.Title, Style = (Style)FindResource(IslandTheme.SettingsTitleText) });
            text.Children.Add(new TextBlock { Text = caption, Style = (Style)FindResource(IslandTheme.SettingsCaptionText) });
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(controls, 1);
            row.Children.Add(text);
            row.Children.Add(controls);

            var card = new Border { Style = (Style)FindResource(IslandTheme.SettingsCard), Child = new StackPanel { Children = { row, host } } };
            cards.Add(card);
            p.Children.Add(card);
        }
        _ = new IslandDragReorder(p, cards, (from, to) =>
        {
            var id = ids[from];
            ids.RemoveAt(from);
            ids.Insert(to, id);
            _settings.Modules = ids.ToList();
            Save();
            _main.ApplyTabOrder();
        });

        int OrderIndex(string id)
        {
            int i = _settings.Modules.FindIndex(x => Same(x, id));
            return i < 0 ? int.MaxValue : i;
        }
    }

    /// <summary>
    /// 「預覽」的預覽:模組有載入就用它;沒載入(關掉的)就暫時建一個只拿預覽用,不呼叫 Initialize,收起時釋放。
    /// </summary>
    private IslandPreview? LookPreview(DiscoveredModule d, out IDisposable? temporary)
    {
        temporary = null;
        object? instance = _modules.FirstOrDefault(m => Same(m.Id, d.Id));
        if (instance is null)
        {
            try { instance = Activator.CreateInstance(d.ModuleType); }
            catch (Exception ex)
            {
                Log.Write($"預覽建立失敗 {d.Id}:{ex.Message}");
                return null;
            }
            // 釋放跟著「收起 / 換頁 / 關視窗」走,不綁 Unloaded(拖曳排序時卡片會暫時拿下來又放回去)
            temporary = instance as IDisposable;
            if (temporary is not null) _temporary.Add(temporary);
        }
        if (instance is not IIslandSettingsPreview source)
        {
            if (temporary is not null) ReleaseTemporary(temporary);
            temporary = null;
            return null;
        }
        return new IslandPreview(source.CreatePreviewStages, instance, title: null);
    }

    private void ReleaseTemporary(IDisposable temp)
    {
        if (!_temporary.Remove(temp)) return;   // 已經釋放過
        try { temp.Dispose(); } catch { }
    }

    /// <summary>「排列與模組」的預覽:照目前的即時狀態順序,中間長條 + 兩側小圓。</summary>
    private IReadOnlyList<PreviewStage> ArrangeStages()
    {
        var candidates = _modules.Where(m => m is IIslandCompact or IIslandActivity && m.Id is not "osd").ToList();
        var order = _settings.LiveOrder
            .Select(id => candidates.FirstOrDefault(m => Same(m.Id, id)))
            .OfType<IIslandModule>()
            .Concat(candidates.Where(m => !_settings.LiveOrder.Any(x => Same(x, m.Id))))
            .ToList();
        var center = order.FirstOrDefault(m => m is IIslandActivity);
        var circles = order
            .Where(m => m is IIslandCompact && m != center && !_settings.LiveHidden.Any(x => Same(x, m.Id)))
            .Take(2)
            .ToList();
        Func<FrameworkElement?>? Circle(int i) => i < circles.Count ? () => LiveSample.Circle(circles[i].Id) : null;
        return
        [
            new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Caption = "平常的膠囊", Seconds = 1.6 },
            new()
            {
                Shape = PreviewShape.Peek,
                Center = center is null ? () => IslandPreview.Row(10, IslandPreview.Text("12月28日 週一", 12.5, dim: true), IslandPreview.Text("14:30", 13, bold: true)) : () => LiveSample.Activity(center.Id, center.Title),
                Left = Circle(0),
                Right = Circle(1),
                Caption = circles.Count == 0
                    ? "照你排的順序:最前面而且在進行的放中間"
                    : $"照你排的順序:中間是{center?.Title ?? "日期時間"},兩側是{string.Join("、", circles.Select(c => c.Title))}",
            },
        ];
    }

    // ── 歡迎 ────────────────────────────────────────────

    private UIElement BuildWelcome()
    {
        var p = new StackPanel();
        p.Children.Add(Caption("Island 是放在螢幕上緣中間的「動態島」:平常完全隱藏,需要時才出現。三個步驟就能開始用。"));
        p.Children.Add(new Border { Height = 6 });

        p.Children.Add(Step("1", "叫出島", $"把滑鼠推到螢幕最上緣的正中間,島會滑下來;點一下固定展開,點別的地方收起。也可以按 {(_settings.Hotkey is { Length: > 0 } h ? h : "快捷鍵")}。",
            "試試看", () => _main.PreviewTheme()));
        p.Children.Add(Step("2", "選天氣的城市", "天氣、下雨提醒都看這個城市。", "設定天氣 →", () => Navigate("天氣")));
        p.Children.Add(Step("3", "挑一個主題", "顏色、圓角、字型都可以換,也能存成自己的主題分享給別人。", "挑主題 →", () => Navigate("主題")));

        p.Children.Add(Section("還可以"));
        p.Children.Add(Caption("· 把檔案、文字、網址、圖片拖到島上暫放(Shelf)\n· 設定 →「捷徑」加常用程式,標星號變成小圓,或按 Ctrl+Alt+1…9\n· 設定 →「排列與模組」打開 行程提醒、剪貼簿紀錄、系統監看(按「預覽」先看長怎樣)\n· 番茄鐘專注時,島只顯示倒數"));
        var done = new Button { Content = "開始使用", Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Style = (Style)FindResource(IslandTheme.SettingsAccentButton) };
        done.Click += (_, _) => Close();
        p.Children.Add(done);
        return p;
    }

    private Border Step(string number, string title, string caption, string action, Action click)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var badge = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        badge.SetResourceReference(Border.BackgroundProperty, IslandTheme.AccentDim);
        var num = new TextBlock { Text = number, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        num.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
        badge.Child = num;
        grid.Children.Add(badge);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource(IslandTheme.SettingsTitleText) });
        text.Children.Add(new TextBlock { Text = caption, Style = (Style)FindResource(IslandTheme.SettingsCaptionText) });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var button = new Button { Content = action, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Style = (Style)FindResource(IslandTheme.SettingsButton) };
        button.Click += (_, _) => click();
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);
        return new Border { Style = (Style)FindResource(IslandTheme.SettingsCard), Child = grid };
    }

    // ── 匯出 / 匯入全部設定 ──

    private void ExportSettings()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "匯出 Island 設定",
            FileName = $"Island 設定 {DateTime.Now:yyyy-MM-dd}.json",
            Filter = "Island 設定 (*.json)|*.json",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            _settings.Save();
            System.IO.File.WriteAllText(dlg.FileName, SettingsBundle.Export(AppPaths.DataDirectory));
        }
        catch (Exception ex) { IslandDialog.Show(this, $"匯出失敗:{ex.Message}"); }
    }

    private void ImportSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "匯入 Island 設定", Filter = "Island 設定 (*.json)|*.json|所有檔案 (*.*)|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            if (new System.IO.FileInfo(dlg.FileName).Length > 4 * 1024 * 1024) throw new System.IO.InvalidDataException("檔案太大,不是 Island 的設定檔");
            int n = SettingsBundle.Import(AppPaths.DataDirectory, System.IO.File.ReadAllText(dlg.FileName));
            Log.Write($"匯入設定:{n} 個檔案");
            if (IslandDialog.Confirm(this, $"已匯入 {n} 個設定檔,要現在重新啟動 Island 套用嗎?", "重新啟動", "稍後"))
                ((App)Application.Current).Restart();
        }
        catch (System.IO.InvalidDataException ex) { IslandDialog.Show(this, ex.Message); }
        catch (Exception ex) { IslandDialog.Show(this, $"匯入失敗:{ex.Message}"); }
    }

    // ── 共用小工具 ─────────────────────────────────────

    private void Save() => _settings.Save();

    private void SaveAndApply()
    {
        _settings.Save();
        _main.ApplySettingsLive();
    }

    /// <summary>快捷鍵:點一下輸入框後直接按下想要的組合(至少一個 Ctrl / Alt / Shift / Win)。</summary>
    private static bool SafeAutoHide()
    {
        try { return Taskbar.IsAutoHide; } catch { return false; }
    }

    /// <summary>
    /// 「工具列」卡片:上面是自動隱藏 Windows 工具列的開關,下面一排選「開始」按鈕放哪裡。
    /// </summary>
    private Border TaskbarCard()
    {
        var p = new StackPanel();

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = "自動隱藏 Windows 工具列", Style = (Style)FindResource(IslandTheme.SettingsTitleText) });
        text.Children.Add(new TextBlock { Text = "和 Windows 設定裡的「自動隱藏工作列」是同一個開關。打開後螢幕下方是空的,滑鼠碰到螢幕下緣工具列還是會出來。關掉 Island 不會自動改回來。", Style = (Style)FindResource(IslandTheme.SettingsCaptionText) });
        top.Children.Add(text);
        var toggle = Toggle(SafeAutoHide(), on =>
        {
            try { Taskbar.SetAutoHide(on); Log.Write($"工具列自動隱藏:{on}"); }
            catch (Exception ex) { Log.Write($"設定工具列自動隱藏失敗:{ex.Message}"); }
        });
        toggle.Margin = new Thickness(16, 0, 0, 0);
        Grid.SetColumn(toggle, 1);
        top.Children.Add(toggle);
        p.Children.Add(top);

        p.Children.Add(new TextBlock { Text = "「開始」按鈕", Margin = new Thickness(0, 16, 0, 0), Style = (Style)FindResource(IslandTheme.SettingsTitleText) });
        p.Children.Add(new TextBlock { Text = "點一下打開 Windows 開始功能表(和按 Windows 鍵一樣)。", Style = (Style)FindResource(IslandTheme.SettingsCaptionText) });

        // 一排四個選項(像 iOS 的分段按鈕)
        var seg = new StackPanel { Orientation = Orientation.Horizontal };
        var box = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = seg,
        };
        var buttons = new List<(StartButtonPlace Place, Border Button)>();
        void Update()
        {
            foreach (var (place, b) in buttons)
                b.Background = place == _settings.StartButton ? new SolidColorBrush(Color.FromRgb(0x48, 0x48, 0x4A)) : Brushes.Transparent;
        }
        foreach (var (place, label) in new[]
        {
            (StartButtonPlace.Row, "一排的左邊"),
            (StartButtonPlace.Strip, "小圓延伸列"),
            (StartButtonPlace.Tabs, "展開分頁列"),
            (StartButtonPlace.Off, "不顯示"),
        })
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(14, 6, 14, 6),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                Child = new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 12.5 },
            };
            b.MouseLeftButtonUp += (_, _) =>
            {
                if (_settings.StartButton == place) return;
                _settings.StartButton = place;
                Save();
                _main.ApplySettingsLive();
                Update();
            };
            buttons.Add((place, b));
            seg.Children.Add(b);
        }
        Update();
        p.Children.Add(box);

        return new Border { Style = (Style)FindResource(IslandTheme.SettingsCard), Child = p };
    }

    private Border HotkeyCard()
    {
        var box = new TextBox
        {
            Text = string.IsNullOrEmpty(_settings.Hotkey) ? "(未設定)" : _settings.Hotkey,
            IsReadOnly = true,
            Width = 170,
            TextAlignment = TextAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            Style = (Style)FindResource(IslandTheme.SettingsTextBox),
        };
        var status = new TextBlock { Style = (Style)FindResource(IslandTheme.SettingsCaptionText) };
        box.GotKeyboardFocus += (_, _) => box.Text = "請按下組合鍵…";
        box.LostKeyboardFocus += (_, _) => box.Text = string.IsNullOrEmpty(_settings.Hotkey) ? "(未設定)" : _settings.Hotkey;
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            var text = GlobalHotkey.Format(System.Windows.Input.Keyboard.Modifiers, key);
            if (text is null) return;   // 還在按修飾鍵
            var old = _settings.Hotkey;
            _settings.Hotkey = text;
            if (_main.ApplyHotkey())
            {
                Save();
                status.Text = $"已設定為 {text}。";
            }
            else
            {
                _settings.Hotkey = old;
                _main.ApplyHotkey();
                status.Text = $"{text} 已經被其他程式使用,換一組試試。";
            }
            box.Text = _settings.Hotkey;
            Keyboard.ClearFocus();
        };
        var clear = new Button { Content = "停用", Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource(IslandTheme.SettingsButton) };
        clear.Click += (_, _) =>
        {
            _settings.Hotkey = "";
            _main.ApplyHotkey();
            Save();
            box.Text = "(未設定)";
            status.Text = "快捷鍵已停用。";
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(box);
        row.Children.Add(clear);

        var card = Card("快捷鍵", "叫出並固定展開島;展開時按 Esc 或再按一次收起。點輸入框後直接按下想要的組合。", row);
        ((Panel)((Grid)card.Child).Children[0]).Children.Add(status);
        return card;
    }

    private void NeedRestart() => RestartBar.Visibility = Visibility.Visible;

    private void OnRestartClick(object sender, RoutedEventArgs e) => ((App)Application.Current).Restart();

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontSize = 22,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 16),
    };

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xB8)),
        Margin = new Thickness(2, 14, 0, 8),
    };

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)),
        TextWrapping = TextWrapping.Wrap,
    };

    private CheckBox Toggle(bool value, Action<bool> changed)
    {
        var box = new CheckBox { IsChecked = value, Style = (Style)FindResource(IslandTheme.SettingsToggle) };
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        return box;
    }

    private Border ToggleCard(string title, string caption, bool value, Action<bool> changed) =>
        Card(title, caption, Toggle(value, changed));

    /// <summary>一張設定卡片:左邊標題 + 說明,右邊控制項(stacked = 控制項放在文字下方)。</summary>
    private Border Card(string title, string caption, UIElement control, bool stacked = false)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource(IslandTheme.SettingsTitleText) });
        if (!string.IsNullOrEmpty(caption))
            text.Children.Add(new TextBlock { Text = caption, Style = (Style)FindResource(IslandTheme.SettingsCaptionText) });

        FrameworkElement content;
        if (stacked)
        {
            var sp = new StackPanel();
            sp.Children.Add(text);
            sp.Children.Add(control);
            content = sp;
        }
        else
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(text);
            if (control is FrameworkElement fe)
            {
                fe.Margin = new Thickness(16, 0, 0, 0);
                fe.VerticalAlignment = VerticalAlignment.Center;   // 說明文字很長時,按鈕不要被拉高
            }
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
            content = grid;
        }
        return new Border { Style = (Style)FindResource(IslandTheme.SettingsCard), Child = content };
    }

    private Border SliderCard(string title, string caption, double min, double max, double step, double value, string unit, Action<double> changed)
    {
        var label = new TextBlock { Width = 52, TextAlignment = TextAlignment.Right, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = step,
            Value = Math.Clamp(value, min, max),
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("Settings.Slider"),
        };
        void UpdateLabel() => label.Text = $"{slider.Value:0}{unit}";
        UpdateLabel();
        slider.ValueChanged += (_, e) =>
        {
            UpdateLabel();
            if (Math.Abs(e.NewValue - e.OldValue) > 0.001) changed(Math.Round(e.NewValue));
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(slider);
        row.Children.Add(label);
        return Card(title, caption, row);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
