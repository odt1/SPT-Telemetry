using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace OdtTelemetry.Host.Commands;

internal static class HostPaths
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 7777;
    public const int DefaultWatchPort = 7778;
    public const string EftProcessName = "EscapeFromTarkov.exe";

    private static readonly string WptDefaultDir = @"C:\Program Files (x86)\Windows Kits\10\Windows Performance Toolkit";
    private static readonly string PresentMonDefaultDir = @"C:\Program Files\Intel\PresentMon\PresentMonConsoleApplication";
    private static readonly Regex PresentMonVerRx = new(@"PresentMon-(\d+(?:\.\d+)*)-x64\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryPerformanceFrequency(out long freq);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryPerformanceCounter(out long counter);

    public static long GetQpcFrequency() => QueryPerformanceFrequency(out long f) && f > 0 ? f : 10_000_000L;
    public static long GetQpcNow() => QueryPerformanceCounter(out long c) ? c : 0L;

    public static bool IsAdmin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string ResolveSptRoot()
    {
        foreach (string key in new[] { "TELEM_SPT_PATH", "SPT_PATH" })
        {
            string val = Environment.GetEnvironmentVariable(key)?.Trim();
            if (!string.IsNullOrEmpty(val)) return val;
        }

        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, EftProcessName)))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        return @"C:\Games\SPT";
    }

    public static string ResolveCapturesDir(string sptRoot = null)
    {
        string env = Environment.GetEnvironmentVariable("TELEM_CAPTURES_DIR")?.Trim();
        if (!string.IsNullOrEmpty(env)) return env;
        string root = string.IsNullOrWhiteSpace(sptRoot) ? ResolveSptRoot() : sptRoot;
        return Path.Combine(root, "BepInEx", "plugins", "ODT-Telemetry", "captures");
    }

    public static string ResolveSymbolsPath()
    {
        string env = Environment.GetEnvironmentVariable("TELEM_SYMBOLS_PATH")?.Trim();
        return !string.IsNullOrEmpty(env) ? env : @"srv*C:\symbols";
    }

    public static string FindOnPath(params string[] names)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string name in names)
        {
            foreach (string d in dirs)
            {
                try
                {
                    string cand = Path.Combine(d.Trim(), name);
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
        }
        return null;
    }

    public static string FindDuckDbExe()
    {
        string env = Environment.GetEnvironmentVariable("TELEM_DUCKDB_EXE")?.Trim();
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        return FindOnPath("duckdb.exe", "duckdb");
    }

    public static string FindWprExe() => FindWptTool("wpr.exe", "TELEM_WPR_EXE");
    public static string FindXperfExe() => FindWptTool("xperf.exe", "TELEM_XPERF_EXE");

    private static string FindWptTool(string toolName, string envKey)
    {
        string env = Environment.GetEnvironmentVariable(envKey)?.Trim();
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        string onPath = FindOnPath(toolName);
        if (onPath != null) return onPath;
        string def = Path.Combine(WptDefaultDir, toolName);
        return File.Exists(def) ? def : null;
    }

    public static string FindPresentMonExe()
    {
        string env = Environment.GetEnvironmentVariable("TELEM_PRESENTMON_EXE")?.Trim();
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        string onPath = FindOnPath("PresentMon-2.6.0-x64.exe", "PresentMon.exe", "PresentMonConsoleApplication.exe");
        if (onPath != null) return onPath;
        if (Directory.Exists(PresentMonDefaultDir))
        {
            var best = Directory.GetFiles(PresentMonDefaultDir, "PresentMon*-x64.exe")
                .OrderByDescending(p => ParseVersionKey(Path.GetFileName(p)))
                .FirstOrDefault();
            if (best != null) return best;
        }
        return null;
    }

    public static string FindMonoGcExe()
    {
        string cand = @"C:\Projects\tools\monogc\gcdescr.exe";
        return File.Exists(cand) ? cand : FindOnPath("gcdescr.exe");
    }

    public static string ExtractEmbeddedWprp()
    {
        string outPath = Path.Combine(Path.GetTempPath(), "odt_telem_eft_cpu.wprp");
        var asm = typeof(HostPaths).Assembly;
        using var stream = asm.GetManifestResourceStream("OdtTelemetry.Host.Resources.eft_cpu.wprp");
        if (stream == null) return null;
        using var fs = File.Create(outPath);
        stream.CopyTo(fs);
        return outPath;
    }

    public static List<string> FindRecentLocalWerDumps(DateTime? aroundUtc, int windowHours = 24)
    {
        var hits = new List<string>();
        if (!OperatingSystem.IsWindows()) return hits;
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps");
            if (!Directory.Exists(dir)) return hits;
            DateTime anchor = aroundUtc ?? DateTime.UtcNow;
            foreach (string path in Directory.GetFiles(dir, "EscapeFromTarkov.exe.*.dmp"))
            {
                var fi = new FileInfo(path);
                if (Math.Abs((fi.LastWriteTimeUtc - anchor).TotalHours) <= windowHours)
                {
                    hits.Add($"{fi.Name} ({fi.LastWriteTimeUtc:yyyy-MM-dd HH:mm:ss}Z, {fi.Length / (1024.0 * 1024.0):F1} MB)");
                }
            }
        }
        catch { }
        return hits;
    }

    public static void OpenInBrowser(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static Version ParseVersionKey(string name)
    {
        var m = PresentMonVerRx.Match(name ?? string.Empty);
        if (m.Success && Version.TryParse(m.Groups[1].Value, out var v)) return v;
        return new Version(0, 0);
    }
}
