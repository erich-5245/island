using System.Windows;
using System.Windows.Controls;
using Island.Core;

namespace Island.Tests;

/// <summary>設定頁的預覽和「進階」:每個模組的預覽都能在沒初始化時建出來(「看看」就是這樣用的)。</summary>
public class SettingsPreviewTests
{
    /// <summary>有做預覽的內建模組(時間頁有自己的預覽,不在這裡)。</summary>
    private static readonly Type[] Modules =
    [
        typeof(Island.Modules.Agents.AgentsModule),
        typeof(Island.Modules.Battery.BatteryModule),
        typeof(Island.Modules.Bluetooth.BluetoothModule),
        typeof(Island.Modules.Calendar.CalendarModule),
        typeof(Island.Modules.Clipboard.ClipboardModule),
        typeof(Island.Modules.Downloads.DownloadsModule),
        typeof(Island.Modules.Links.LinksModule),
        typeof(Island.Modules.Media.MediaModule),
        typeof(Island.Modules.Mic.MicModule),
        typeof(Island.Modules.Network.NetworkModule),
        typeof(Island.Modules.Notify.NotifyModule),
        typeof(Island.Modules.Osd.OsdModule),
        typeof(Island.Modules.Privacy.PrivacyModule),
        typeof(Island.Modules.Reminder.ReminderModule),
        typeof(Island.Modules.Shelf.ShelfModule),
        typeof(Island.Modules.SysMon.SysMonModule),
        typeof(Island.Modules.Timer.TimerModule),
        typeof(Island.Modules.Todo.TodoModule),
        typeof(Island.Modules.Update.UpdateModule),
        typeof(Island.Modules.Weather.WeatherModule),
    ];

    public static IEnumerable<object[]> ModuleTypes() => Modules.Select(t => new object[] { t });

    [Theory]
    [MemberData(nameof(ModuleTypes))]
    public void Preview_builds_without_initialize(Type type)
    {
        RunSta(() =>
        {
            var module = Activator.CreateInstance(type)!;
            var source = Assert.IsAssignableFrom<IIslandSettingsPreview>(module);
            var stages = source.CreatePreviewStages();
            Assert.NotEmpty(stages);
            Assert.NotEqual(PreviewShape.Hidden, stages[^1].Shape);   // 停在看得到的樣子
            foreach (var stage in stages)
            {
                stage.Center?.Invoke();
                stage.Left?.Invoke();
                stage.Right?.Invoke();
                Assert.InRange(stage.Seconds, 0.4, 10);
            }
            Assert.InRange(stages.Sum(s => s.Seconds), 0.4, 12);   // 一輪大約 6~8 秒內
        });
    }

    [Fact]
    public void Every_builtin_module_with_ui_has_a_preview()
    {
        var core = typeof(IIslandModule).Assembly;
        var all = Modules.Select(t => t.Assembly).Distinct().SelectMany(a => a.GetTypes())
            .Where(t => typeof(IIslandModule).IsAssignableFrom(t) && !t.IsAbstract)
            .Where(t => t.Name != "ClockModule");   // 時間頁本來就有自己的預覽
        Assert.All(all, t => Assert.True(typeof(IIslandSettingsPreview).IsAssignableFrom(t), t.Name));
    }

    [Fact]
    public void Advanced_counts_cards_not_headings_and_remembers_state()
    {
        RunSta(() =>
        {
            var store = new HashSet<string>();
            IslandSettingsUI.AdvancedIsOpen = store.Contains;
            IslandSettingsUI.AdvancedSetOpen = (k, open) => { if (open) store.Add(k); else store.Remove(k); };
            try
            {
                var block = (StackPanel)IslandSettingsUI.Advanced("test", IslandSettingsUI.Section("段落"), new Border(), new Border());
                var head = (StackPanel)block.Children[0];
                var body = (StackPanel)block.Children[1];
                Assert.Contains(head.Children.OfType<TextBlock>(), t => t.Text == "2 項");
                Assert.Equal(Visibility.Collapsed, body.Visibility);

                store.Add("test");
                var again = (StackPanel)IslandSettingsUI.Advanced("test", new Border());
                Assert.Equal(Visibility.Visible, again.Children[1].Visibility);
            }
            finally
            {
                IslandSettingsUI.AdvancedIsOpen = null;
                IslandSettingsUI.AdvancedSetOpen = null;
            }
        });
    }

    [Fact]
    public void Preview_control_builds_with_metrics()
    {
        RunSta(() =>
        {
            IslandPreview.Metrics = () => new IslandPreviewMetrics(200, 36, 320, 380, 170, 1, true);
            try
            {
                var p = new IslandPreview(() => [new PreviewStage { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30") }]);
                p.Replay();   // 沒載入畫面也不能出錯
            }
            finally { IslandPreview.Metrics = null; }
        });
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
