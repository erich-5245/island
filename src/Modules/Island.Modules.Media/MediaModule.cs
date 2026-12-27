using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Island.Core;
using Windows.Media.Control;
using GsmtcManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using GsmtcSession = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Island.Modules.Media;

/// <summary>
/// 正在播放。使用 Windows 的全域媒體控制(和音量提示框裡的媒體卡片同一套),
/// Spotify、瀏覽器(YouTube 等)、媒體播放器、VLC… 只要有接系統媒體控制的都能顯示與控制。
///
/// 效能:完全事件驅動。系統通知「換歌 / 播放狀態 / 時間軸」改變時才更新;
/// 進度條只有在展開且停在這個分頁、而且正在播放時,才每秒更新一次。
/// </summary>
public sealed class MediaModule : IslandModuleBase, IIslandActivity, IIslandExpandAware, IIslandCompact, IIslandSettingsPage, IIslandSettingsPreview
{
    /// <summary>暫停後多久才算「沒有活動」(換歌時狀態會短暫跳動,避免膠囊閃爍)。</summary>
    private static readonly TimeSpan InactiveGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RefreshDebounce = TimeSpan.FromMilliseconds(60);

    private GsmtcManager? _manager;
    private readonly List<GsmtcSession> _subscribed = [];
    private GsmtcSession? _session;
    private string? _sessionId;

    private DispatcherTimer? _refreshTimer;
    private DispatcherTimer? _graceTimer;
    private DispatcherTimer? _progressTimer;
    private bool _mediaDirty = true;
    private int _mediaVersion;
    private bool _expanded;
    private bool _activityActive;

    private MediaView? _view;
    private readonly SystemVolume _volume = new();
    private bool _volumeOpen;
    private string? _trackKey;   // 用來判斷「換歌」:來源 + 標題 + 歌手
    private static readonly TimeSpan AnnounceDuration = TimeSpan.FromSeconds(3);
    private MediaActivityView? _activityView;
    private MediaCompactView? _compactView;

    public override string Id => "media";
    public override string Title => "播放";

    /// <summary>目前顯示的內容(只在 UI 執行緒讀寫)。</summary>
    public MediaSnapshot Current { get; private set; } = MediaSnapshot.Empty;

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _activityActive;

    private MediaOptions _options = new();

    protected override void OnInitialize()
    {
        _options = MediaOptions.Load(Host.GetModuleDataDirectory(Id));
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = RefreshDebounce };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); _ = RefreshAsync(); };
        _graceTimer = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = InactiveGrace };
        _graceTimer.Tick += (_, _) => { _graceTimer.Stop(); SetActivity(false); };
        _progressTimer = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _progressTimer.Tick += (_, _) => _view?.UpdateProgress(Current);

        _volume.ExternalChange += (level, muted) =>
            Host.Dispatcher.BeginInvoke(() => { if (_volumeOpen) _view?.ShowVolume(level, muted, true); });

        _ = InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            _manager = await GsmtcManager.RequestAsync();
            _manager.SessionsChanged += (_, _) => ScheduleRefresh(sessionsChanged: true);
            _manager.CurrentSessionChanged += (_, _) => ScheduleRefresh();
            Host.Dispatcher.Invoke(() => ScheduleRefresh(sessionsChanged: true));
        }
        catch (Exception ex)
        {
            Host.Log($"媒體:無法取得系統媒體控制:{ex.Message}");
        }
    }

    public FrameworkElement CreateActivityView() => _activityView ??= new MediaActivityView(Current, _options.Visualizer);

    // ── 設定頁 ──
    public string SettingsTitle => "播放";

    public FrameworkElement CreateSettingsView()
    {
        var card = new System.Windows.Controls.Border();
        card.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsCard);
        var grid = new System.Windows.Controls.Grid();
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
        var text = new System.Windows.Controls.StackPanel();
        var title = new System.Windows.Controls.TextBlock { Text = "音樂律動" };
        title.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsTitleText);
        var caption = new System.Windows.Controls.TextBlock { Text = "播放時長條右邊的 4 根小柱子跟著音量跳動。只在看得到時更新(約 1% CPU),關掉改成靜態的喇叭圖示。重新啟動 Island 後套用。" };
        caption.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsCaptionText);
        text.Children.Add(title);
        text.Children.Add(caption);
        grid.Children.Add(text);
        var toggle = new System.Windows.Controls.CheckBox { IsChecked = _options.Visualizer, Margin = new Thickness(16, 0, 0, 0) };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, IslandTheme.SettingsToggle);
        toggle.Checked += (_, _) => { _options.Visualizer = true; _options.Save(Host.GetModuleDataDirectory(Id)); IslandPreview.Invalidate(this); };
        toggle.Unchecked += (_, _) => { _options.Visualizer = false; _options.Save(Host.GetModuleDataDirectory(Id)); IslandPreview.Invalidate(this); };
        System.Windows.Controls.Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);
        card.Child = grid;

        var page = new System.Windows.Controls.StackPanel();
        page.Children.Add(card);
        page.Children.Add(IslandSettingsUI.ToggleCard("流動光影",
            "播放分頁的背景用專輯封面的顏色做成流動的光。開著會比較耗電:流動時 CPU 大約多用 1%。只在展開、停在播放分頁而且正在播放時才流動,收起來就停,平常不耗資源。Windows 關掉「動畫效果」時也會自動關掉。",
            _options.FlowingLight, on =>
            {
                _options.FlowingLight = on;
                _options.Save(Host.GetModuleDataDirectory(Id));
                UpdateGlow();
                IslandPreview.Invalidate(this);
            }));
        return page;
    }

    public IReadOnlyList<PreviewStage> CreatePreviewStages()
    {
        var c1 = System.Windows.Media.Color.FromRgb(0x6A, 0x5A, 0xCD);
        var c2 = System.Windows.Media.Color.FromRgb(0xE0, 0x7A, 0x9A);
        bool bars = _options.Visualizer, glow = _options.FlowingLight;
        return
        [
            new()
            {
                Shape = PreviewShape.Peek,
                Center = () => IslandPreview.Row(8, IslandPreview.Art(20, c1, c2), IslandPreview.Text("Sample Song", 13),
                    bars ? IslandPreview.Bars() : IslandPreview.Glyph("\uE767", 13, accent: true)),
                Right = () => IslandPreview.Art(20, c1, c2),
                Caption = bars ? "正在播放時,中間長條顯示歌名,右邊小柱子跟著音樂跳" : "正在播放時,中間長條顯示歌名",
                Seconds = 2.6,
            },
            new()
            {
                Shape = PreviewShape.Expanded,
                Center = () =>
                {
                    var body = IslandPreview.Row(12,
                        IslandPreview.Art(64, c1, c2),
                        IslandPreview.Column(6, IslandPreview.Text("Sample Song", 15, bold: true), IslandPreview.Text("Island", 12, dim: true),
                            IslandPreview.Progress(0.4, 150),
                            IslandPreview.Row(18, IslandPreview.Glyph("\uE892", 13), IslandPreview.Glyph("\uE769", 15), IslandPreview.Glyph("\uE893", 13))));
                    var panel = IslandPreview.Panel("播放", body, "時間", "播放", "Shelf");
                    if (!glow) return panel;
                    var light = new System.Windows.Controls.Border
                    {
                        Margin = new Thickness(-14, -10, -14, -10),
                        Background = new System.Windows.Media.RadialGradientBrush(System.Windows.Media.Color.FromArgb(0x70, c1.R, c1.G, c1.B), System.Windows.Media.Colors.Transparent)
                        { Center = new Point(0.25, 0.7), GradientOrigin = new Point(0.25, 0.7), RadiusX = 0.7, RadiusY = 0.9 },
                    };
                    var light2 = new System.Windows.Controls.Border
                    {
                        Margin = new Thickness(-14, -10, -14, -10),
                        Background = new System.Windows.Media.RadialGradientBrush(System.Windows.Media.Color.FromArgb(0x55, c2.R, c2.G, c2.B), System.Windows.Media.Colors.Transparent)
                        { Center = new Point(0.8, 0.3), GradientOrigin = new Point(0.8, 0.3), RadiusX = 0.6, RadiusY = 0.8 },
                    };
                    return new System.Windows.Controls.Grid { Children = { light, light2, panel } };
                },
                Caption = glow ? "展開的播放頁,背景是用封面顏色做的流動光影" : "展開的播放頁:上一首、播放 / 暫停、下一首、進度",
            },
        ];
    }

    public bool IsCompactRelevant => _activityActive;

    /// <summary>點小圓「直接執行」(設定 → 即時狀態可以選;預設是打開分頁)。</summary>
    public string? CompactActionLabel => "播放 / 暫停";
    public void RunCompactAction(int index) { TogglePlayPause(); }
    public FrameworkElement CreateCompactView() => _compactView ??= new MediaCompactView(Current);

    public override FrameworkElement CreateExpandedView() => _view ??= new MediaView(this);

    // ── 系統事件 → 去抖動後在 UI 執行緒重新整理 ─────────────

    private bool _resubscribe;

    private void ScheduleRefresh(bool sessionsChanged = false, bool mediaChanged = false)
    {
        // 系統事件來自背景執行緒
        Host.Dispatcher.BeginInvoke(() =>
        {
            _resubscribe |= sessionsChanged;
            _mediaDirty |= mediaChanged;
            _refreshTimer!.Stop();
            _refreshTimer.Start();
        });
    }

    private void Resubscribe()
    {
        foreach (var s in _subscribed)
        {
            s.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            s.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            s.TimelinePropertiesChanged -= OnTimelineChanged;
        }
        _subscribed.Clear();
        if (_manager is null) return;

        // 訂閱所有工作階段的播放狀態:任何一個開始播放都能立刻切過去
        foreach (var s in _manager.GetSessions())
        {
            s.PlaybackInfoChanged += OnPlaybackInfoChanged;
            s.MediaPropertiesChanged += OnMediaPropertiesChanged;
            s.TimelinePropertiesChanged += OnTimelineChanged;
            _subscribed.Add(s);
        }
    }

    private void OnPlaybackInfoChanged(GsmtcSession s, PlaybackInfoChangedEventArgs e) => ScheduleRefresh();
    private void OnMediaPropertiesChanged(GsmtcSession s, MediaPropertiesChangedEventArgs e) => ScheduleRefresh(mediaChanged: true);

    /// <summary>
    /// 播放中瀏覽器大約每 4～5 秒就會送一次時間軸更新。進度只有展開時才看得到,
    /// 所以收合時直接忽略(展開時會整個重新讀一次),閒置時不被喚醒。
    /// </summary>
    private void OnTimelineChanged(GsmtcSession s, TimelinePropertiesChangedEventArgs e)
    {
        if (Volatile.Read(ref _expandedFlag) != 0) ScheduleRefresh();
    }

    private int _expandedFlag;   // 給背景執行緒讀的 _expanded

    /// <summary>選出要顯示的工作階段:優先「正在播放」的,其次系統認定的目前工作階段。</summary>
    private GsmtcSession? PickSession()
    {
        if (_manager is null) return null;
        var sessions = _manager.GetSessions();
        foreach (var s in sessions)
        {
            try
            {
                if (s.GetPlaybackInfo()?.PlaybackStatus == PlaybackStatus.Playing) return s;
            }
            catch { /* 工作階段可能剛好關閉 */ }
        }
        // 目前顯示的那個還在的話維持不變(暫停時不要跳到別的)
        if (_sessionId is not null)
        {
            var same = sessions.FirstOrDefault(s => s.SourceAppUserModelId == _sessionId);
            if (same is not null) return same;
        }
        return _manager.GetCurrentSession();
    }

    private async Task RefreshAsync()
    {
        try
        {
            if (_resubscribe)
            {
                _resubscribe = false;
                Resubscribe();
            }

            var session = PickSession();
            var id = session?.SourceAppUserModelId;
            if (id != _sessionId)
            {
                _sessionId = id;
                _mediaDirty = true;
            }
            _session = session;

            if (session is null)
            {
                Apply(MediaSnapshot.Empty);
                return;
            }

            var snapshot = Current with { AppId = id ?? "", AppName = FriendlyAppName(id) };
            snapshot = ReadPlayback(session, snapshot);

            if (_mediaDirty)
            {
                _mediaDirty = false;
                int version = ++_mediaVersion;
                var props = await session.TryGetMediaPropertiesAsync();
                if (version != _mediaVersion) return;   // 等待期間又換歌了,交給下一次
                var thumb = await LoadThumbnailAsync(props?.Thumbnail);
                if (version != _mediaVersion) return;
                // 取色在背景算(縮圖已經 Freeze,可以跨執行緒),不佔畫面的時間
                var source = thumb as BitmapSource;
                var (palette, glow) = await Task.Run(() => (AlbumColor.Palette(source), AlbumColor.GlowPalette(source)));
                if (version != _mediaVersion) return;
                Color? albumColor = palette.Count > 0 ? palette[0] : null;
                Host.Log($"媒體:封面主色 {(albumColor?.ToString() ?? "無(灰階/無封面)")} 光影 {string.Join(" ", glow)}");   // 不記歌名(隱私)
                snapshot = ReadPlayback(session, snapshot with
                {
                    Title = props?.Title ?? "",
                    Artist = string.IsNullOrEmpty(props?.Artist) ? props?.AlbumArtist ?? "" : props!.Artist,
                    Thumbnail = thumb,
                    AlbumColor = albumColor,
                    AlbumPalette = glow,
                });
            }

            Apply(snapshot);
            AnnounceIfTrackChanged(snapshot);
        }
        catch (Exception ex)
        {
            Host.Log($"媒體:更新失敗:{ex.Message}");
        }
    }

    private static MediaSnapshot ReadPlayback(GsmtcSession session, MediaSnapshot s)
    {
        var info = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        var controls = info?.Controls;
        return s with
        {
            HasSession = true,
            IsPlaying = info?.PlaybackStatus == PlaybackStatus.Playing,
            CanPrevious = controls?.IsPreviousEnabled ?? false,
            CanNext = controls?.IsNextEnabled ?? false,
            CanSeek = controls?.IsPlaybackPositionEnabled ?? false,
            CanPlayPause = (controls?.IsPlayPauseToggleEnabled ?? false)
                           || (controls?.IsPlayEnabled ?? false) || (controls?.IsPauseEnabled ?? false),
            Position = timeline is null ? TimeSpan.Zero : timeline.Position - timeline.StartTime,
            Duration = timeline is null ? TimeSpan.Zero : timeline.EndTime - timeline.StartTime,
            PositionUpdatedAt = timeline?.LastUpdatedTime ?? DateTimeOffset.Now,
        };
    }

    private static async Task<ImageSource?> LoadThumbnailAsync(Windows.Storage.Streams.IRandomAccessStreamReference? reference)
    {
        if (reference is null) return null;
        try
        {
            using var winStream = await reference.OpenReadAsync();
            using var stream = winStream.AsStreamForRead();
            var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            buffer.Position = 0;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 160;          // 只需要小圖,省記憶體
            image.StreamSource = buffer;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private void Apply(MediaSnapshot snapshot)
    {
        Current = snapshot;
        UpdateAccent();
        _view?.Update(snapshot);
        UpdateGlow();
        _activityView?.Update(snapshot);
        _compactView?.Update(snapshot);
        UpdateProgressTimer();

        bool active = snapshot.HasSession && snapshot.IsPlaying && !string.IsNullOrEmpty(snapshot.Title);
        if (active)
        {
            _graceTimer!.Stop();
            SetActivity(true);
        }
        else if (_activityActive && !_graceTimer!.IsEnabled)
        {
            _graceTimer.Start();
        }
    }

    /// <summary>換歌(而且正在播放)時讓膠囊短暫出現。啟動時讀到的第一首不算。</summary>
    private void AnnounceIfTrackChanged(MediaSnapshot s)
    {
        if (string.IsNullOrEmpty(s.Title)) return;
        var key = $"{s.AppId}|{s.Title}|{s.Artist}";
        if (key == _trackKey) return;
        bool first = _trackKey is null;
        _trackKey = key;
        if (!first && s.IsPlaying) Host.Announce(Id, AnnounceDuration);
    }

    private void SetActivity(bool active)
    {
        if (_activityActive == active) return;
        _activityActive = active;
        UpdateAccent();
        Host.Log(active ? $"媒體:開始播放 {Current.AppName}" : "媒體:停止播放");
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>播放中(含暫停後的短暫緩衝)用專輯主色當整個島的強調色;否則回到中性。</summary>
    private void UpdateAccent()
    {
        Color? accent = _activityActive || Current.IsPlaying ? Current.AlbumColor : null;
        if (Nullable.Equals(accent, _accent)) return;
        _accent = accent;
        Host.SetAccent(accent);
    }

    private Color? _accent;

    // ── 控制 ─────────────────────────────────────────────

    /// <summary>跳到整首的某個比例(0~1)。畫面先樂觀更新,系統之後會送時間軸通知校正。</summary>
    public async void Seek(double fraction)
    {
        var session = _session;
        if (session is null || Current.Duration <= TimeSpan.Zero) return;
        try
        {
            var timeline = session.GetTimelineProperties();
            var target = TimeSpan.FromTicks((long)(Current.Duration.Ticks * Math.Clamp(fraction, 0, 1)));
            Current = Current with { Position = target, PositionUpdatedAt = DateTimeOffset.Now };
            _view?.UpdateProgress(Current);
            bool ok = await session.TryChangePlaybackPositionAsync((timeline.StartTime + target).Ticks);
            if (!ok) Host.Log("媒體:來源拒絕跳轉");
        }
        catch (Exception ex)
        {
            Host.Log($"媒體:跳轉失敗:{ex.Message}");
        }
    }

    /// <summary>切到正在播放的程式(播放分頁點來源名稱),然後收起島。</summary>
    public void SwitchToSource()
    {
        var s = Current;
        if (!s.HasSession || _switching) return;   // 連點兩下不要同時找兩次
        _switching = true;
        Host.Collapse();
        // 等島收起來、滑鼠離開後再切,避免切過去的視窗又被島的點擊處理搶回焦點
        Host.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (!await SourceWindow.ActivateAsync(s.AppId, s.Title, Host.Log)) Host.Log($"媒體:切不到 {s.AppName}");
            }
            catch (Exception ex) { Host.Log($"媒體:切換失敗 {ex.GetType().Name}"); }
            finally { _switching = false; }
        }, DispatcherPriority.Background);
    }

    private bool _switching;

    public void TogglePlayPause() => Run(s => s.TryTogglePlayPauseAsync().AsTask());
    public void Next() => Run(s => s.TrySkipNextAsync().AsTask());
    public void Previous() => Run(s => s.TrySkipPreviousAsync().AsTask());

    private async void Run(Func<GsmtcSession, Task<bool>> action)
    {
        var session = _session;
        if (session is null) return;
        try { await action(session); }
        catch (Exception ex) { Host.Log($"媒體:控制失敗:{ex.Message}"); }
    }

    // ── 展開時才更新進度條 ───────────────────────────────

    // ── 音量(系統主音量) ───────────────────────────────

    /// <summary>設定音量(0~1)。調整音量時順便解除靜音。回傳目前是否靜音。</summary>
    public bool SetVolume(float level)
    {
        if (!_volumeOpen) return false;
        _volume.Level = level;
        if (_volume.Muted && level > 0) _volume.Muted = false;
        return _volume.Muted;
    }

    /// <summary>切換靜音,回傳切換後是否靜音。</summary>
    public bool ToggleMute()
    {
        if (!_volumeOpen) return false;
        _volume.Muted = !_volume.Muted;
        return _volume.Muted;
    }

    public void OnExpanded()
    {
        _expanded = true;
        _volumeOpen = _volume.Open();   // 每次重新取得預設裝置,插拔耳機後也正確
        if (!_volumeOpen) Host.Log($"媒體:讀不到系統音量 {_volume.LastError}");
        _view?.ShowVolume(_volume.Level, _volume.Muted, _volumeOpen);
        Volatile.Write(ref _expandedFlag, 1);
        _view?.Update(Current);
        UpdateGlow();
        UpdateProgressTimer();
        ScheduleRefresh();   // 收合期間略過了時間軸更新,展開時重新讀一次
    }

    public void OnCollapsed()
    {
        _expanded = false;
        _volumeOpen = false;
        _volume.Close();
        Volatile.Write(ref _expandedFlag, 0);
        UpdateGlow();
        UpdateProgressTimer();
    }

    /// <summary>
    /// 流動光影只在「展開 + 停在播放分頁(外殼換分頁時會呼叫 OnCollapsed)+ 正在播放」時流動;
    /// 設定關掉、或 Windows 關掉「動畫效果」時整層不顯示。
    /// </summary>
    private void UpdateGlow()
    {
        if (_view is null) return;
        bool on = _options.FlowingLight && SystemParameters.ClientAreaAnimation;
        _view.SetGlow(on, _expanded, Current.IsPlaying, Current);
    }

    private void UpdateProgressTimer()
    {
        bool run = _expanded && Current.IsPlaying && Current.Duration > TimeSpan.Zero;
        if (run && !_progressTimer!.IsEnabled) _progressTimer.Start();
        else if (!run) _progressTimer?.Stop();
    }

    private static string FriendlyAppName(string? appId)
    {
        if (string.IsNullOrEmpty(appId)) return "";
        var lower = appId.ToLowerInvariant();
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("msedge")) return "Edge";
        if (lower.Contains("firefox")) return "Firefox";
        if (lower.Contains("zunemusic")) return "媒體播放器";
        if (lower.Contains("applemusic") || lower.Contains("appleinc.")) return "Apple Music";
        if (lower.Contains("vlc")) return "VLC";
        var name = appId.Split('!')[0].Split('_')[0];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }

    public override void Dispose()
    {
        _refreshTimer?.Stop();
        _graceTimer?.Stop();
        _progressTimer?.Stop();
        _volume.Dispose();
        _manager = null;
        _subscribed.Clear();
        base.Dispose();
    }
}

/// <summary>某一刻的播放資訊(不可變)。</summary>
public sealed record MediaSnapshot
{
    public static readonly MediaSnapshot Empty = new();

    public bool HasSession { get; init; }
    public string AppId { get; init; } = "";
    public string AppName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public ImageSource? Thumbnail { get; init; }
    /// <summary>封面代表色;黑白封面為 null。</summary>
    public Color? AlbumColor { get; init; }
    /// <summary>封面的主要顏色(最多 4 個,給流動光影);黑白封面是幾種灰,沒有封面是空的。</summary>
    public IReadOnlyList<Color> AlbumPalette { get; init; } = [];
    public bool IsPlaying { get; init; }
    public bool CanPrevious { get; init; }
    public bool CanNext { get; init; }
    public bool CanPlayPause { get; init; }
    /// <summary>來源是否允許跳轉播放位置。</summary>
    public bool CanSeek { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTimeOffset PositionUpdatedAt { get; init; }

    /// <summary>依「上次更新的位置 + 經過時間」推算現在的位置(系統不會每秒通知)。</summary>
    public TimeSpan EstimatedPosition
    {
        get
        {
            var pos = Position;
            if (IsPlaying) pos += DateTimeOffset.Now - PositionUpdatedAt;
            if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
            if (Duration > TimeSpan.Zero && pos > Duration) pos = Duration;
            return pos;
        }
    }
}

/// <summary>%LOCALAPPDATA%\Island\modules\media\options.json</summary>
internal sealed class MediaOptions
{
    public bool Visualizer { get; set; } = true;
    /// <summary>播放分頁背景的流動光影。</summary>
    public bool FlowingLight { get; set; } = true;

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
    };

    public static MediaOptions Load(string dir)
    {
        try
        {
            var file = System.IO.Path.Combine(dir, "options.json");
            if (System.IO.File.Exists(file)) return System.Text.Json.JsonSerializer.Deserialize<MediaOptions>(System.IO.File.ReadAllText(file), JsonOptions) ?? new();
        }
        catch { }
        return new();
    }

    public void Save(string dir)
    {
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "options.json"), System.Text.Json.JsonSerializer.Serialize(this, JsonOptions));
        }
        catch { }
    }
}
