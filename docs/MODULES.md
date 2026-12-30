# 寫一個 Island 外掛模組

Island 的每個功能（時間、天氣、Shelf…）都是一個**模組**。你可以自己寫模組，編譯成 dll，放進外掛資料夾，不用改 Island 本身、也不用重新安裝。

完整範例在 [`samples/Island.Modules.Countdown`](../samples/Island.Modules.Countdown)（倒數日：展開分頁、跳出提示、膠囊右側小提示、設定頁、存檔都有示範）。

## 五分鐘上手

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download) 和已經裝好的 Island。

**1. 建立專案**

```powershell
dotnet new classlib -n Island.Modules.Hello -f net10.0-windows10.0.19041.0
```

dll 的名字**一定要是 `Island.Modules.<名稱>`**，Island 只載入這種名字的檔案。

**2. 改 `Island.Modules.Hello.csproj`**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>
    <UseWPF>true</UseWPF>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
  </PropertyGroup>
  <ItemGroup>
    <!-- 引用已安裝的 Island 裡的 Island.Core.dll；Private=false：不要把它複製到輸出 -->
    <Reference Include="Island.Core">
      <HintPath>$(LOCALAPPDATA)\Programs\Island\Island.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

在這個 repo 裡開發的話，改成引用原始碼專案（見範例的 csproj）。

**3. 寫模組**（刪掉 `Class1.cs`，新增 `HelloModule.cs`）

```csharp
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.Core;

// 必填：用哪一版模組 API 寫的
[assembly: IslandModuleApi(IslandApi.Version)]

namespace Island.Modules.Hello;

public sealed class HelloModule : IslandModuleBase
{
    public override string Id => "hello";      // 穩定、小寫、不要和別的模組重複
    public override string Title => "你好";     // 分頁和設定裡顯示的名稱

    protected override void OnInitialize()
    {
        Host.Log("Hello 模組啟動了");
        SetBadge(new IslandBadge("Hi"));        // 收合時膠囊右側的小提示，null = 不顯示
    }

    // 展開島之後，這個模組分頁的內容
    public override FrameworkElement CreateExpandedView() => new TextBlock
    {
        Text = "Hello, Island!",
        FontSize = 24,
        Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
```

**4. 建置並放進外掛資料夾**

```powershell
dotnet build -c Release
```

把 `bin\Release\net10.0-windows10.0.19041.0\` 裡的檔案（`Island.Modules.Hello.dll`、`.deps.json` 和你用到的 NuGet 套件 dll）複製到：

```
%LOCALAPPDATA%\Island\plugins\Hello\
```

一個外掛一個資料夾。Island 設定 →「排列與模組」→「進階」裡有「打開外掛資料夾」。不用複製 `Island.Core.dll`、`Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`，Island 本身就有。

範例的 csproj 有一個 `DeployToIsland` target，會自動做這一步：

```powershell
dotnet build samples\Island.Modules.Countdown -c Release -p:DeployToIsland=true
```

**5. 重新啟動 Island**

模組會出現在分頁列，也會出現在設定 →「排列與模組」的模組清單（標示「外掛」，可以關掉）。沒有載入的話，同一頁上方「有外掛沒有載入」會寫原因，`%LOCALAPPDATA%\Island\island.log` 也有紀錄。

## 模組能做什麼

基本的 `IIslandModule`（繼承 `IslandModuleBase` 最省事）之外，想要哪個能力就實作哪個介面：

| 介面 | 做什麼 | 內建的例子 |
|---|---|---|
| `IIslandActivity` | 有事情發生時在膠囊上短暫顯示一排（配合 `Host.Announce`） | 換歌、充電、下載完成 |
| `IIslandCompact` | 縮成長條兩側的小圓 | 計時器進度環、Shelf 數量 |
| `IIslandCompactStrip` | 滑鼠停在小圓上往旁邊延伸 | 捷徑列出開著的視窗 |
| `IIslandSettingsPage` | 設定視窗裡自己的一頁 | 天氣選城市 |
| `IIslandDropTarget` | 接收拖到島上的檔案、文字 | Shelf |
| `IIslandPeekProvider` | 滑鼠移到膠囊上時左側的內容 | 日期 |
| `IIslandExpandAware` | 知道自己的分頁何時顯示 / 隱藏 | 顯示時才重新整理 |
| `IIslandFocus` | 專注模式：暫停其他模組的提示 | 番茄鐘 |
| `IIslandNumberHotkeys` | 接收 Ctrl+Alt+1…9 | 捷徑 |

每個介面的細節寫在 [`src/Island.Core`](../src/Island.Core) 原始碼的註解裡。

外殼透過 `Host`（`IIslandHost`）提供：

- `Host.Dispatcher`：UI 執行緒
- `Host.GetModuleDataDirectory(Id)`：自己的資料夾 `%LOCALAPPDATA%\Island\modules\<id>`，存設定、快取用
- `Host.Log(...)`：寫進 island.log
- `Host.Announce(Id, 時間)`：在島上短暫顯示
- `Host.Expand(Id)` / `Host.Collapse()`：展開到自己的分頁 / 收合
- `Host.SetAccent(顏色)`：設定整個島的強調色
- `Host.SendToModule("shelf", data)`：把檔案交給別的模組

`Island.Core` 也有幾個現成的小工具（Island 0.3 起），內建模組自己也在用：

| 工具 | 做什麼 |
|---|---|
| `IslandInput.Ask(提示, 最大長度, 說明)` | 跳出一個小輸入框讓使用者打字（島本身不搶焦點，不能直接打字），按 Esc 回傳 null |
| `IslandSettingsUI.Card / ToggleCard / HotkeyCard / Button / Caption` | 設定頁的卡片、開關、快捷鍵輸入、按鈕，外觀和 Island 的設定頁一致 |
| `IslandJson.Load<T>(路徑)` / `Save(路徑, 值)` | 讀寫自己的設定檔（壞掉時回傳預設值；寫入先寫暫存檔，不會寫壞） |
| `IslandHotkey` | 全域快捷鍵：`new IslandHotkey(按下時要做的事)`，`Set("Ctrl+Alt+M")` 回傳是否註冊成功 |

用了這些工具的外掛，要裝在 Island 0.3 以上才能載入。

## 規則

- **所有成員都在 UI 執行緒上被呼叫。** 從背景執行緒（網路、計時器、系統事件）更新畫面或觸發事件，要先 `Host.Dispatcher.BeginInvoke(...)`。`SetBadge` 可以從任何執行緒呼叫。
- **閒置時不要耗資源。** Island 的目標是閒置時 CPU 接近 0。不要每秒輪詢，優先用系統事件；一定要定時的話，間隔拉長，或只在分頁展開時（`IIslandExpandAware`）才更新。
- **Create\*View 只會被呼叫一次**（設定頁除外，每次開設定都會呼叫），請把畫面存起來，資料變了再更新內容。
- **`Id` 發佈後不要改**，它是 settings.json 裡的鍵。
- **畫面跟著主題走**：顏色用 `SetResourceReference(..., IslandTheme.AccentSoft)` 這類資源鍵，設定頁用 `IslandTheme.Settings*` 樣式，外觀才會和 Island 一致。
- 例外會被外殼接住並寫進 log，不會讓 Island 當掉，但你的畫面可能就不見了。重要的地方自己 try/catch，再用 `Host.Log` 留紀錄。
- 外掛和 Island 有一樣的權限，能讀寫你的檔案、連網路。只安裝信任的人寫的外掛。

## 版本相容

`[assembly: IslandModuleApi(IslandApi.Version)]` 會把你編譯時的 API 版本記在 dll 裡。Island 啟動時檢查：

- 外掛的版本比 Island 新 → 不載入，請使用者更新 Island
- 外掛的版本比 Island 能支援的最舊版本還舊 → 不載入，請作者更新外掛
- 沒有標示 → 不載入

API 只有在**不相容**的修改（刪掉或改名介面成員、改參數、改既有行為）時才升版。新增選用介面、新增有預設實作的成員不會升版，舊外掛照常能用。

## 分享你的外掛

把外掛資料夾壓成 zip 給別人，對方解壓到 `%LOCALAPPDATA%\Island\plugins\` 就好。想讓它變成 Island 內建功能，歡迎在 GitHub 開 Pull Request：把專案放進 `src/Modules/`，用 `Directory.Build.props` 的共用設定（見[開發文件的〈新增模組〉](DEVELOPMENT.md#新增模組)）。
