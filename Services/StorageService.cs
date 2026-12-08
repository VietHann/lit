using System.Text.Encodings.Web;
using System.Text.Json;
using System.IO.Compression;
using LiteLogin.Models;

namespace LiteLogin.Services;

public sealed class StorageService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Lock _sync = new();
    public string AppBaseDirectory { get; }
    public string ConfigFilePath { get; }
    public AppDatabase Db { get; private set; } = new();

    public StorageService(string? customBaseDir = null)
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        AppBaseDirectory = !string.IsNullOrWhiteSpace(customBaseDir)
            ? customBaseDir
            : (!string.IsNullOrWhiteSpace(exeDir) ? exeDir : AppContext.BaseDirectory);

        var configDir = Path.Combine(AppBaseDirectory, "Data");
        Directory.CreateDirectory(configDir);
        ConfigFilePath = Path.Combine(configDir, "litelogin_db.json");
        Load();
    }

    public string GetDataRootDirectory()
    {
        var localData = Path.Combine(AppBaseDirectory, "Data");
        var configured = Db.Settings.DataDirectory;
        string root;
        if (string.IsNullOrWhiteSpace(configured))
        {
            root = localData;
        }
        else if (!Directory.Exists(configured) && Directory.Exists(localData))
        {
            // Portable folder moved to a new location; seamlessly follow local Data folder
            root = localData;
            Db.Settings.DataDirectory = string.Empty;
        }
        else
        {
            root = configured;
        }

        Directory.CreateDirectory(root);
        return root;
    }

    public string GetProfilesRootDirectory()
    {
        var dir = Path.Combine(GetDataRootDirectory(), "Profiles");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetProfileDirectory(string profileId)
    {
        var safeId = string.Concat(profileId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        if (string.IsNullOrWhiteSpace(safeId))
            throw new ArgumentException("Invalid profile ID.", nameof(profileId));

        return Path.Combine(GetProfilesRootDirectory(), safeId);
    }

    public void Load()
    {
        lock (_sync)
        {
            if (File.Exists(ConfigFilePath))
            {
                try
                {
                    var json = File.ReadAllText(ConfigFilePath);
                    var loaded = JsonSerializer.Deserialize<AppDatabase>(json, JsonOpts);
                    if (loaded != null)
                    {
                        Db = loaded;
                    }
                }
                catch
                {
                    var backupPath = ConfigFilePath + $".corrupt.{DateTime.Now:yyyyMMddHHmmss}.bak";
                    File.Copy(ConfigFilePath, backupPath, overwrite: true);
                    Db = new AppDatabase();
                }
            }

            EnsureDefaults();
        }
    }

    private void EnsureDefaults()
    {
        if (Db.Groups.All(g => g.Id != "default"))
        {
            Db.Groups.Insert(0, new ProfileGroup
            {
                Id = "default",
                Name = "Mặc định",
                Description = "Nhóm mặc định"
            });
        }

        // Keep DataDirectory empty by default so Portable app folders can move anywhere freely
        if (!string.IsNullOrWhiteSpace(Db.Settings.DataDirectory))
        {
            var defaultLocal = Path.Combine(AppBaseDirectory, "Data");
            if (Db.Settings.DataDirectory.Equals(defaultLocal, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(Db.Settings.DataDirectory))
            {
                Db.Settings.DataDirectory = string.Empty;
            }
        }

        var (chrome, edge) = BrowserDetector.DetectInstalledBrowsers();
        if (string.IsNullOrWhiteSpace(Db.Settings.ChromeExecutablePath) && !string.IsNullOrWhiteSpace(chrome))
            Db.Settings.ChromeExecutablePath = chrome;
        if (string.IsNullOrWhiteSpace(Db.Settings.EdgeExecutablePath) && !string.IsNullOrWhiteSpace(edge))
            Db.Settings.EdgeExecutablePath = edge;

        var fpChrome = BrowserDetector.FindFingerprintChromium();
        if (!string.IsNullOrWhiteSpace(fpChrome) && Db.Settings.DefaultBrowser == BrowserEngineType.Chrome && Db.Profiles.Count <= 1)
            Db.Settings.DefaultBrowser = BrowserEngineType.FingerprintChromium;
        else if (string.IsNullOrWhiteSpace(Db.Settings.ChromeExecutablePath) && !string.IsNullOrWhiteSpace(Db.Settings.EdgeExecutablePath))
            Db.Settings.DefaultBrowser = BrowserEngineType.Edge;

        NormalizeOrder();
    }

    public static int ComputeDeterministicSeed(string profileId)
    {
        unchecked
        {
            uint hash = 2166136261u;
            foreach (char c in profileId)
            {
                hash ^= c;
                hash *= 16777619u;
            }
            // Full 30-bit positive seed range (100_000_000 .. 1_999_999_999) for rich C++ GPU/CPU/RAM/Canvas entropy
            return 100_000_000 + (int)(hash % 1_899_999_999u);
        }
    }

    public void NormalizeOrder()
    {
        var usedApiIds = new HashSet<int>();
        int nextAutoApiId = 100001;

        foreach (var p in Db.Profiles)
        {
            if (p.ApiId > 0 && usedApiIds.Add(p.ApiId))
            {
                if (p.ApiId >= 100000 && p.ApiId < 200000 && p.ApiId >= nextAutoApiId)
                    nextAutoApiId = p.ApiId + 1;
            }
        }

        for (var i = 0; i < Db.Profiles.Count; i++)
        {
            var p = Db.Profiles[i];
            p.DisplayOrder = i + 1;
            if (p.ApiId <= 0 || (!usedApiIds.Contains(p.ApiId) && Db.Profiles.Count(x => x.ApiId == p.ApiId) > 1))
            {
                while (usedApiIds.Contains(nextAutoApiId)) nextAutoApiId++;
                p.ApiId = nextAutoApiId++;
                usedApiIds.Add(p.ApiId);
            }
            if (p.FingerprintSeed <= 0)
            {
                p.FingerprintSeed = ComputeDeterministicSeed(p.Id);
            }
            // Repair legacy non-Windows WebGL strings if accidentally saved on Windows
            if (p.WebGlVendor is "Intel Inc." or "Intel Open Source Technology Center" or "Apple" or "NVIDIA Corporation" or "ATI Technologies Inc.")
            {
                p.WebGlVendor = string.Empty;
                p.WebGlRenderer = string.Empty;
            }
            if (p.ScreenWidth <= 0 || p.ScreenWidth < 1280) p.ScreenWidth = 1920;
            if (p.ScreenHeight <= 0 || p.ScreenHeight < 720) p.ScreenHeight = 1080;
        }
    }

    public BrowserProfile? FindByApiIdOrId(string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return null;
        lock (_sync)
        {
            if (int.TryParse(rawId.Trim(), out int apiId))
            {
                var byApi = Db.Profiles.FirstOrDefault(p => p.ApiId == apiId);
                if (byApi != null) return byApi;
                if (apiId >= 1 && apiId <= Db.Profiles.Count)
                    return Db.Profiles[apiId - 1];
            }
            return Db.Profiles.FirstOrDefault(p => p.Id.Equals(rawId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public void Save()
    {
        lock (_sync)
        {
            NormalizeOrder();
            var dir = Path.GetDirectoryName(ConfigFilePath)!;
            Directory.CreateDirectory(dir);
            var tmpPath = ConfigFilePath + ".tmp";
            var json = JsonSerializer.Serialize(Db, JsonOpts);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, ConfigFilePath, overwrite: true);
        }
    }

    public BrowserProfile AddProfile(BrowserProfile profile)
    {
        lock (_sync)
        {
            if (LicenseGuardService.CurrentLicense is { MaxProfiles: > 0 } lic &&
                Db.Profiles.Count >= lic.MaxProfiles)
            {
                throw new InvalidOperationException(
                    $"Gói bản quyền hiện tại giới hạn tối đa {lic.MaxProfiles} Profile. Vui lòng liên hệ quản trị viên để mở rộng.");
            }

            profile.DisplayOrder = Db.Profiles.Count + 1;
            Db.Profiles.Add(profile);
            Directory.CreateDirectory(GetProfileDirectory(profile.Id));
            Save();
            return profile;
        }
    }

    public BrowserProfile CloneProfile(BrowserProfile source, bool copyCookiesAndStorage)
    {
        var clone = source.Clone($"{source.Name} (Copy)");
        AddProfile(clone);

        if (copyCookiesAndStorage)
        {
            var srcDir = GetProfileDirectory(source.Id);
            var dstDir = GetProfileDirectory(clone.Id);
            CopyEssentialProfileData(srcDir, dstDir);
        }

        return clone;
    }

    private static void CopyEssentialProfileData(string srcProfileDir, string dstProfileDir)
    {
        var srcDefault = Path.Combine(srcProfileDir, "Default");
        if (!Directory.Exists(srcDefault)) return;

        var dstDefault = Path.Combine(dstProfileDir, "Default");
        Directory.CreateDirectory(dstDefault);

        // Copy Local State (encryption metadata within same user account) + Preferences + Cookies/Storage
        var rootFiles = new[] { "Local State" };
        foreach (var rf in rootFiles)
        {
            var s = Path.Combine(srcProfileDir, rf);
            if (File.Exists(s))
            {
                try { File.Copy(s, Path.Combine(dstProfileDir, rf), overwrite: true); } catch { }
            }
        }

        var defaultFiles = new[] { "Preferences", "Secure Preferences", "Cookies", "Bookmarks" };
        foreach (var df in defaultFiles)
        {
            var s = Path.Combine(srcDefault, df);
            if (File.Exists(s))
            {
                try { File.Copy(s, Path.Combine(dstDefault, df), overwrite: true); } catch { }
            }
        }

        var subDirs = new[] { "Network", "Local Storage", "Session Storage", "IndexedDB" };
        foreach (var sub in subDirs)
        {
            var sDir = Path.Combine(srcDefault, sub);
            if (Directory.Exists(sDir))
            {
                CopyDirectorySafe(sDir, Path.Combine(dstDefault, sub));
            }
        }
    }

    private static void CopyDirectorySafe(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("LOCK", StringComparison.OrdinalIgnoreCase))
                continue;
            try { File.Copy(file, Path.Combine(targetDir, name), overwrite: true); } catch { }
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectorySafe(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }

    public void DeleteProfile(string profileId, bool deleteDiskData = true)
    {
        lock (_sync)
        {
            Db.Profiles.RemoveAll(p => p.Id == profileId);
            Save();
        }

        if (deleteDiskData)
        {
            var dir = GetProfileDirectory(profileId);
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    public long CleanProfileCache(string profileId)
    {
        var dir = GetProfileDirectory(profileId);
        if (!Directory.Exists(dir)) return 0;

        string[] cacheRelativePaths =
        [
            "Cache",
            "Code Cache",
            "GPUCache",
            "ShaderCache",
            "GrShaderCache",
            "GraphiteDawnCache",
            "Crashpad",
            Path.Combine("Default", "Cache"),
            Path.Combine("Default", "Code Cache"),
            Path.Combine("Default", "GPUCache"),
            Path.Combine("Default", "DawnWebGPUCache"),
            Path.Combine("Default", "DawnGraphiteCache"),
            Path.Combine("Default", "Service Worker", "CacheStorage"),
            Path.Combine("Default", "Service Worker", "ScriptCache")
        ];

        long freedBytes = 0;
        foreach (var rel in cacheRelativePaths)
        {
            var target = Path.Combine(dir, rel);
            if (!Directory.Exists(target)) continue;
            freedBytes += CalculateDirectorySize(target);
            try { Directory.Delete(target, recursive: true); } catch { }
        }

        return freedBytes;
    }

    public void ResetProfileSiteData(string profileId)
    {
        var dir = GetProfileDirectory(profileId);
        if (Directory.Exists(dir))
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        Directory.CreateDirectory(dir);
    }

    public long GetProfileDiskSize(string profileId)
    {
        var dir = GetProfileDirectory(profileId);
        return Directory.Exists(dir) ? CalculateDirectorySize(dir) : 0;
    }

    public static long CalculateDirectorySize(string path)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }

    // ── Profile ZIP export ────────────────────────────────────────────────────
    /// <summary>
    /// Exports selected profiles (config + optional browser data) to a .zip file.
    /// Format: litelogin_profiles_export_manifest.json + Profiles/<id>/ subdirs.
    /// </summary>
    public void ExportProfilesZip(IEnumerable<string> profileIds, string zipPath, bool includeBrowserData)
    {
        var ids = profileIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var profiles = Db.Profiles.Where(p => ids.Contains(p.Id)).ToList();
        if (profiles.Count == 0)
            throw new InvalidOperationException("Không có Profile nào được chọn để xuất.");

        // Build manifest: profiles + their groups
        var usedGroupIds = profiles.Select(p => p.GroupId).ToHashSet();
        var groups = Db.Groups.Where(g => usedGroupIds.Contains(g.Id)).ToList();
        var manifest = new
        {
            Version = 1,
            ExportedAt = DateTime.UtcNow,
            Profiles = profiles,
            Groups = groups
        };

        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        // Write manifest JSON
        var manifestJson = JsonSerializer.Serialize(manifest, JsonOpts);
        var manifestEntry = zip.CreateEntry("litelogin_profiles_export_manifest.json", CompressionLevel.SmallestSize);
        using (var sw = new StreamWriter(manifestEntry.Open()))
            sw.Write(manifestJson);

        // Optionally include browser data directories
        if (includeBrowserData)
        {
            foreach (var profile in profiles)
            {
                var profDir = GetProfileDirectory(profile.Id);
                if (!Directory.Exists(profDir)) continue;
                foreach (var file in Directory.EnumerateFiles(profDir, "*", SearchOption.AllDirectories))
                {
                    // Skip .lock files and large cache dirs
                    var rel = Path.GetRelativePath(profDir, file);
                    var defPrefix = $"Default{Path.DirectorySeparatorChar}";
                    if (rel.StartsWith("Cache", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("Code Cache", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("GPUCache", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith(defPrefix + "Cache", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith(defPrefix + "Code Cache", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith(defPrefix + "GPUCache", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("_ll_proxy_auth", StringComparison.OrdinalIgnoreCase) ||
                        rel.Contains("ShaderCache", StringComparison.OrdinalIgnoreCase) ||
                        rel.Contains("GrShaderCache", StringComparison.OrdinalIgnoreCase) ||
                        rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                        rel.Equals("LOCK", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var entryName = $"Profiles/{profile.Id}/{rel.Replace('\\', '/')}";
                    try { zip.CreateEntryFromFile(file, entryName, CompressionLevel.SmallestSize); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Imports profiles from a .zip produced by ExportProfilesZip.
    /// Returns (importedCount, skippedCount, messages).
    /// </summary>
    public (int imported, int skipped, List<string> log) ImportProfilesZip(string zipPath, bool overwriteExisting)
    {
        int imported = 0, skipped = 0;
        var log = new List<string>();

        using var zip = ZipFile.OpenRead(zipPath);
        var manifestEntry = zip.GetEntry("litelogin_profiles_export_manifest.json")
            ?? throw new InvalidOperationException("Tệp ZIP không hợp lệ: thiếu manifest.");

        string manifestJson;
        using (var sr = new StreamReader(manifestEntry.Open()))
            manifestJson = sr.ReadToEnd();

        using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);
        var root = doc.RootElement;

        // Parse profiles
        var profilesEl = root.GetProperty("Profiles");
        var incomingProfiles = JsonSerializer.Deserialize<List<BrowserProfile>>(profilesEl.GetRawText(), JsonOpts) ?? [];

        // Parse groups (optional)
        if (root.TryGetProperty("Groups", out var groupsEl))
        {
            var incomingGroups = JsonSerializer.Deserialize<List<ProfileGroup>>(groupsEl.GetRawText(), JsonOpts) ?? [];
            foreach (var g in incomingGroups)
            {
                if (Db.Groups.All(eg => eg.Id != g.Id))
                    Db.Groups.Add(g);
            }
        }

        foreach (var profile in incomingProfiles)
        {
            var existing = Db.Profiles.FirstOrDefault(p => p.Id == profile.Id);
            if (existing != null && !overwriteExisting)
            {
                skipped++;
                log.Add($"Bỏ qua [{profile.Name}] — đã tồn tại (ID: {profile.Id})");
                continue;
            }

            if (existing != null)
                Db.Profiles.Remove(existing);

            Db.Profiles.Add(profile);
            Directory.CreateDirectory(GetProfileDirectory(profile.Id));

            // Restore browser data if present in zip
            var prefix = $"Profiles/{profile.Id}/";
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !e.FullName.EndsWith("/")))
            {
                var rel = entry.FullName[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.Combine(GetProfileDirectory(profile.Id), rel);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
                catch { }
            }

            imported++;
            log.Add($"✅ Nhập [{profile.Name}] (ID: {profile.Id})");
        }

        Save();
        return (imported, skipped, log);
    }
}
