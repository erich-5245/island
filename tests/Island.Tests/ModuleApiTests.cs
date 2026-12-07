using Island.App.Modules;
using Xunit;

namespace Island.Tests;

public class ModuleApiTests
{
    [Fact]
    public void Same_version_loads() => Assert.Null(ModuleLoader.CheckApiVersion(1, current: 1, minSupported: 1));

    [Fact]
    public void Older_but_supported_version_loads() => Assert.Null(ModuleLoader.CheckApiVersion(2, current: 3, minSupported: 2));

    [Fact]
    public void Missing_version_is_rejected() =>
        Assert.Contains("IslandModuleApi", ModuleLoader.CheckApiVersion(null, current: 1, minSupported: 1));

    [Fact]
    public void Newer_plugin_asks_to_update_Island() =>
        Assert.Contains("更新 Island", ModuleLoader.CheckApiVersion(3, current: 2, minSupported: 1));

    [Fact]
    public void Too_old_plugin_asks_to_update_plugin() =>
        Assert.Contains("更新這個外掛", ModuleLoader.CheckApiVersion(1, current: 3, minSupported: 2));
}
