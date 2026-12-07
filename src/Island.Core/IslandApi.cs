namespace Island.Core;

/// <summary>
/// 模組 API 的版本。外掛模組(放在 %LOCALAPPDATA%\Island\plugins 的)要用
/// <c>[assembly: IslandModuleApi(IslandApi.Version)]</c> 標示自己是用哪一版寫的,
/// 外殼依此判斷能不能載入,不相容時在設定 →「模組」顯示原因,而不是執行到一半出錯。
/// </summary>
/// <remarks>
/// 只有「不相容」的修改才升 <see cref="Version"/>:刪掉或改名介面成員、改參數、改既有行為。
/// 新增選用介面、新增有預設實作的成員不用升。
/// 升版後如果舊外掛已經不能用,把 <see cref="MinSupported"/> 一起調高。
/// </remarks>
public static class IslandApi
{
    /// <summary>目前外殼提供的模組 API 版本。</summary>
    public const int Version = 1;

    /// <summary>外殼還能載入的最舊 API 版本。</summary>
    public const int MinSupported = 1;
}

/// <summary>標示這個組件(外掛模組)是用哪一版模組 API 寫的。寫法:<c>[assembly: IslandModuleApi(IslandApi.Version)]</c>。</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class IslandModuleApiAttribute(int version) : Attribute
{
    public int Version { get; } = version;
}
