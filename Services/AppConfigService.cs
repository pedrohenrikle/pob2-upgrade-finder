using System.Text;
using System.Text.Json;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public class AppConfigService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly object _lock = new();
    private readonly IConfiguration _configuration;

    public string DataDir { get; }
    public string CacheDir { get; }
    public string TempDir { get; }
    public string ConfigPath { get; }
    public AppConfig Config { get; private set; }

    public AppConfigService(IConfiguration configuration)
    {
        _configuration = configuration;
        DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoB2UpgradeFinder");
        CacheDir = Path.Combine(DataDir, "cache");
        TempDir = Path.Combine(DataDir, "tmp");
        ConfigPath = Path.Combine(DataDir, "config.json");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(TempDir);
        Config = LoadConfig();
    }

    private AppConfig LoadConfig()
    {
        AppConfig cfg;
        if (File.Exists(ConfigPath))
        {
            try
            {
                cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), JsonOpts) ?? new AppConfig();
            }
            catch
            {
                cfg = new AppConfig();
            }
        }
        else
        {
            cfg = new AppConfig();
        }

        if (string.IsNullOrWhiteSpace(cfg.PoBInstallDir) || !Directory.Exists(cfg.PoBInstallDir))
            cfg.PoBInstallDir = AutoDetectPoBInstallDir();

        if (string.IsNullOrWhiteSpace(cfg.PoBDocumentsDir) || !Directory.Exists(cfg.PoBDocumentsDir))
            cfg.PoBDocumentsDir = AutoDetectPoBDocumentsDir();

        if (cfg.Port <= 0)
            cfg.Port = _configuration.GetValue("AppSettings:Port", 5080);

        if (cfg.CacheMinutes <= 0)
            cfg.CacheMinutes = _configuration.GetValue("AppSettings:CacheMinutes", 20);

        return cfg;
    }

    public void SaveConfig(AppConfig updated)
    {
        lock (_lock)
        {
            Config = updated;
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Config, JsonOpts), new UTF8Encoding(false));
        }
    }

    public static string AutoDetectPoBInstallDir()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(roaming, "Path of Building Community (PoE2)"),
            Path.Combine(local, "Path of Building Community (PoE2)"),
            Path.Combine(local, "Programs", "Path of Building Community (PoE2)"),
            @"C:\Program Files\Path of Building Community (PoE2)",
            @"C:\Program Files (x86)\Path of Building Community (PoE2)"
        ];
        return candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "lua51.dll")) && File.Exists(Path.Combine(d, "Launch.lua"))) ?? "";
    }

    public static string AutoDetectPoBDocumentsDir()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var oneDrive = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive", "Documents");
        string[] candidates =
        [
            Path.Combine(docs, "Path of Building (PoE2)"),
            Path.Combine(oneDrive, "Path of Building (PoE2)")
        ];
        return candidates.FirstOrDefault(Directory.Exists) ?? "";
    }

    public List<string> ListLocalBuilds()
    {
        var list = new List<string>();
        var docsDir = Config.PoBDocumentsDir;
        if (!string.IsNullOrWhiteSpace(docsDir))
        {
            var buildsDir = Path.Combine(docsDir, "Builds");
            if (Directory.Exists(buildsDir))
            {
                list.AddRange(Directory.GetFiles(buildsDir, "*.xml", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc));
            }
        }
        return list;
    }
}
