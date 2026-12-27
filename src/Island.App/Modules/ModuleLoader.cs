using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Island.App.Infrastructure;
using Island.Core;

namespace Island.App.Modules;

/// <summary>找到的模組。PluginFile = 外掛的 dll 路徑;內建模組是 null。</summary>
internal sealed record DiscoveredModule(string Id, string Title, bool DefaultOn, string? PluginFile, Type ModuleType);

/// <summary>沒有載入的外掛,以及原因(顯示在設定 →「模組」)。</summary>
internal sealed record PluginProblem(string File, string Message);

/// <summary>
/// 載入模組:
/// - 內建模組:程式目錄下的 Island.Modules.*.dll。
/// - 外掛模組:%LOCALAPPDATA%\Island\plugins\&lt;資料夾&gt;\Island.Modules.*.dll,
///   每個資料夾各自一個 <see cref="AssemblyLoadContext"/>(自己帶的相依套件不會互相衝突),
///   Island.Core 和外殼共用。外掛必須用 <see cref="IslandModuleApiAttribute"/> 標示 API 版本。
/// 外殼不直接引用任何模組型別,新增模組不需要改這裡。
/// </summary>
internal static class ModuleLoader
{
    private const string Pattern = "Island.Modules.*.dll";

    /// <summary>找到的所有模組(含停用的),給設定視窗的「模組」頁使用。</summary>
    public static IReadOnlyList<DiscoveredModule> Discovered { get; private set; } = [];

    /// <summary>沒有載入的外掛與原因。</summary>
    public static IReadOnlyList<PluginProblem> Problems { get; private set; } = [];

    /// <summary>外掛資料夾:%LOCALAPPDATA%\Island\plugins。</summary>
    public static string PluginDirectory => Path.Combine(AppPaths.DataDirectory, "plugins");

    /// <summary>模組是否要載入:使用者關掉的不載入;預設關閉的模組要使用者打開才載入。</summary>
    public static bool IsEnabled(IslandSettings settings, string id, bool defaultOn)
    {
        if (settings.DisabledModules.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase))) return false;
        return defaultOn || settings.EnabledModules.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>設定頁切換模組開關。</summary>
    public static void SetEnabled(IslandSettings settings, string id, bool defaultOn, bool on)
    {
        settings.DisabledModules.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        settings.EnabledModules.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (on && !defaultOn) settings.EnabledModules.Add(id);
        if (!on && defaultOn) settings.DisabledModules.Add(id);
    }

    /// <summary>
    /// 外掛標示的 API 版本能不能載入。null = 可以;否則是給使用者看的原因。
    /// </summary>
    public static string? CheckApiVersion(int? declared, int current = IslandApi.Version, int minSupported = IslandApi.MinSupported)
    {
        if (declared is null)
            return "沒有標示模組 API 版本,請在外掛裡加上 [assembly: IslandModuleApi(IslandApi.Version)] 後重新建置";
        if (declared > current)
            return $"需要較新版的 Island(外掛用的是 API {declared},這版 Island 是 {current}),請更新 Island";
        if (declared < minSupported)
            return $"是為舊版 Island 寫的(API {declared},最舊支援 {minSupported}),請更新這個外掛";
        return null;
    }

    public static IReadOnlyList<IIslandModule> LoadAll(IslandSettings settings, IIslandHost host)
    {
        var found = new List<(IIslandModule Module, string? Plugin)>();
        var problems = new List<PluginProblem>();

        // 內建模組
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, Pattern))
        {
            Assembly assembly;
            try { assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path); }
            catch (Exception ex)
            {
                Log.Write($"模組組件載入失敗 {Path.GetFileName(path)}:{ex.Message}");
                continue;
            }
            foreach (var module in CreateModules(assembly, path, null))
                found.Add((module, null));
        }

        // 外掛模組
        foreach (var path in EnumeratePlugins())
        {
            var shortName = Path.GetRelativePath(PluginDirectory, path);
            if (File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "Island.Core.dll")))
                Log.Write($"外掛 {shortName}:資料夾裡有 Island.Core.dll,會被忽略(一律使用 Island 自己的)");

            Assembly assembly;
            try { assembly = new PluginLoadContext(path).LoadFromAssemblyPath(path); }
            catch (Exception ex)
            {
                problems.Add(new(shortName, $"無法載入:{ex.Message}"));
                continue;
            }

            var problem = CheckApiVersion(SafeApiVersion(assembly));
            if (problem is not null)
            {
                problems.Add(new(shortName, problem));
                continue;
            }

            foreach (var module in CreateModules(assembly, path, problems))
            {
                if (found.Any(f => string.Equals(f.Module.Id, module.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    problems.Add(new(shortName, $"模組 ID「{module.Id}」和已載入的模組重複,請換一個 ID"));
                    SafeDispose(module);
                    continue;
                }
                found.Add((module, path));
            }
        }

        foreach (var p in problems) Log.Write($"外掛沒有載入 {p.File}:{p.Message}");
        Problems = problems;
        Discovered = found.Select(f => new DiscoveredModule(f.Module.Id, f.Module.Title, f.Module.EnabledByDefault, f.Plugin, f.Module.GetType())).ToList();

        var ordered = found
            .Select(f => f.Module)
            .Where(m => IsEnabled(settings, m.Id, m.EnabledByDefault))
            .OrderBy(m => OrderOf(settings.Modules, m.Id))
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var (m, _) in found.Where(f => !IsEnabled(settings, f.Module.Id, f.Module.EnabledByDefault))) SafeDispose(m);

        var loaded = new List<IIslandModule>(ordered.Count);
        foreach (var module in ordered)
        {
            try
            {
                module.Initialize(host);
                loaded.Add(module);
            }
            catch (Exception ex)
            {
                Log.Write($"模組初始化失敗 {module.Id}:{ex}");
                var plugin = found.First(f => f.Module == module).Plugin;
                if (plugin is not null)
                    problems.Add(new(Path.GetRelativePath(PluginDirectory, plugin), $"初始化失敗:{ex.Message}"));
                SafeDispose(module);
            }
        }

        Log.Write("已載入模組:" + string.Join(", ", loaded.Select(m => m.Id)));
        return loaded;
    }

    /// <summary>plugins 資料夾本身和下一層子資料夾裡的 Island.Modules.*.dll(不再往下找,避免掃到外掛自己的 bin)。</summary>
    private static IEnumerable<string> EnumeratePlugins()
    {
        var root = PluginDirectory;
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.EnumerateFiles(root, Pattern)
                .Concat(Directory.EnumerateDirectories(root).SelectMany(d => Directory.EnumerateFiles(d, Pattern)))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Write($"讀取外掛資料夾失敗:{ex.Message}");
            return [];
        }
    }

    private static List<IIslandModule> CreateModules(Assembly assembly, string path, List<PluginProblem>? problems)
    {
        var modules = new List<IIslandModule>();
        IEnumerable<Type> types;
        try { types = assembly.GetExportedTypes(); }
        catch (Exception ex)
        {
            // 通常是外掛用到這版 Island.Core 沒有的型別
            Report($"讀取型別失敗(可能和這版 Island 不相容):{FirstMessage(ex)}");
            types = ex is ReflectionTypeLoadException rtle ? rtle.Types.OfType<Type>() : [];
        }

        foreach (var type in types)
        {
            if (type is not { IsClass: true, IsAbstract: false, IsPublic: true }) continue;
            if (!typeof(IIslandModule).IsAssignableFrom(type)) continue;
            if (type.GetConstructor(Type.EmptyTypes) is null) continue;
            try
            {
                modules.Add((IIslandModule)Activator.CreateInstance(type)!);
            }
            catch (Exception ex)
            {
                Report($"建立 {type.FullName} 失敗:{FirstMessage(ex)}");
            }
        }
        return modules;

        void Report(string message)
        {
            Log.Write($"模組 {Path.GetFileName(path)}:{message}");
            problems?.Add(new(Path.GetRelativePath(PluginDirectory, path), message));
        }
    }

    private static int? SafeApiVersion(Assembly assembly)
    {
        try { return assembly.GetCustomAttribute<IslandModuleApiAttribute>()?.Version; }
        catch { return null; }
    }

    private static string FirstMessage(Exception ex) => ex switch
    {
        ReflectionTypeLoadException r when r.LoaderExceptions.FirstOrDefault(e => e is not null) is { } inner => inner.Message,
        TargetInvocationException { InnerException: { } inner } => inner.Message,
        _ => ex.Message,
    };

    private static void SafeDispose(IIslandModule module)
    {
        try { module.Dispose(); }
        catch (Exception ex) { Log.Write($"模組釋放失敗 {module.Id}:{ex.Message}"); }
    }

    private static int OrderOf(List<string> order, string id)
    {
        var i = order.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? int.MaxValue : i;
    }

    /// <summary>
    /// 一個外掛資料夾的載入環境:外掛自己帶的相依 dll 從它的資料夾載入;
    /// Island.Core 和 .NET / WPF 等外殼已經有的組件一律用外殼那份(型別才對得上)。
    /// </summary>
    private sealed class PluginLoadContext(string pluginPath) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(pluginPath))
    {
        /// <summary>外殼和執行階段本身的組件名稱(TRUSTED_PLATFORM_ASSEMBLIES)。</summary>
        private static readonly HashSet<string> Shared = new(
            ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(Path.GetFileNameWithoutExtension)!,
            StringComparer.OrdinalIgnoreCase) { "Island.Core" };

        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);
        private readonly string _dir = Path.GetDirectoryName(pluginPath)!;

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is null || Shared.Contains(name.Name)) return null;
            var path = _resolver.ResolveAssemblyToPath(name);
            if (path is null)
            {
                var local = Path.Combine(_dir, name.Name + ".dll");
                if (File.Exists(local)) path = local;
            }
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}
