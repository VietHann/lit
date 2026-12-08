using Microsoft.Win32;
using LiteLogin.Models;

namespace LiteLogin.Services;

public static class BrowserDetector
{
    public static (string ChromePath, string EdgePath) DetectInstalledBrowsers()
    {
        return (FindChrome(), FindEdge());
    }

    public static string FindFingerprintChromium()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Engines", "FingerprintChromium", "chrome.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "Engines", "FingerprintChromium", "chrome.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Engines", "FingerprintChromium", "chrome.exe")),
            @"C:\Users\Mazino\.gemini\antigravity\scratch\LiteLogin\Engines\FingerprintChromium\chrome.exe"
        ];
        return FirstExisting(candidates);
    }

    public static string ResolveExecutable(BrowserProfile profile, AppSettings settings)
    {
        return profile.BrowserType switch
        {
            BrowserEngineType.FingerprintChromium => FirstExisting(FindFingerprintChromium(), settings.ChromeExecutablePath, FindChrome(), settings.EdgeExecutablePath, FindEdge()),
            BrowserEngineType.Custom when !string.IsNullOrWhiteSpace(profile.CustomBrowserPath) && File.Exists(profile.CustomBrowserPath)
                => profile.CustomBrowserPath,
            BrowserEngineType.Edge => FirstExisting(settings.EdgeExecutablePath, FindEdge(), settings.ChromeExecutablePath, FindChrome()),
            _ => FirstExisting(settings.ChromeExecutablePath, FindChrome(), settings.EdgeExecutablePath, FindEdge())
        };
    }

    private static string FirstExisting(params string[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return c;
        }
        return string.Empty;
    }

    public static string FindChrome()
    {
        string[] paths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
            ReadAppPathRegistry("chrome.exe")
        ];
        return FirstExisting(paths);
    }

    public static string FindEdge()
    {
        string[] paths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe"),
            ReadAppPathRegistry("msedge.exe")
        ];
        return FirstExisting(paths);
    }

    private static string ReadAppPathRegistry(string exeName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            var val = key?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(val))
                return val.Trim('"');
        }
        catch { }
        return string.Empty;
    }
}
