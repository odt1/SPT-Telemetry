using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace OdtTelemetry.Preloader;

/// <summary>
/// Lightweight BepInEx 5 preloader patcher (`BepInEx/patchers/ODT-Telemetry.Preloader.dll`).
/// Runs BEFORE Chainloader loads ANY plugin (`A..Z`, including EngineFixes), loads OdtHangWatch.dll
/// by explicit full path so Preloader and Plugin share one module handle, opens blackbox.bin +
/// native crash handlers, detects Wine/Proton, and records startup plugin breadcrumbs via public
/// BepInEx ILogListener (zero fragile Chainloader Harmony patching).
/// </summary>
public static class CrashPreloader
{
    public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("OdtHangWatch.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtCrash_Init(string capturesDir, string blackboxPath, uint flags);

    [DllImport("OdtHangWatch.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_SetBreadcrumb(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string phase,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detail);

    [DllImport("OdtHangWatch.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_RefreshModules();

    private static volatile bool _nativeReady;
    private static StartupBreadcrumbListener _listener;

    public static void Patch(AssemblyDefinition assembly)
    {
        // Zero IL modifications required.
    }

    public static void Initialize()
    {
        try
        {
            string pluginDir = Path.Combine(Paths.PluginPath, "ODT-Telemetry");
            string dllPath = Path.Combine(pluginDir, "OdtHangWatch.dll");
            if (!File.Exists(dllPath))
            {
                // Silently no-op if user deleted the plugin folder while leaving the preloader behind.
                return;
            }

            if (LoadLibraryW(dllPath) == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                try
                {
                    var log = Logger.CreateLogSource("ODT-Telemetry.Preloader");
                    log.LogWarning($"Failed to load OdtHangWatch.dll (Win32={err}): {dllPath}");
                    Logger.Sources.Remove(log);
                }
                catch { }
                return;
            }

            string capturesDir = Path.Combine(pluginDir, "captures");
            Directory.CreateDirectory(capturesDir);
            string blackboxPath = Path.Combine(pluginDir, "blackbox.bin");

            int rc = OdtCrash_Init(capturesDir, blackboxPath, 0u);
            if (rc == 0)
            {
                _nativeReady = true;
                OdtCrash_SetBreadcrumb("preloader_init", "BepInEx preloader initialized");
            }
        }
        catch
        {
            _nativeReady = false;
        }
    }

    public static void Finish()
    {
        if (!_nativeReady) return;
        try
        {
            OdtCrash_SetBreadcrumb("chainloader_start", "Starting BepInEx plugin Chainloader");
            OdtCrash_RefreshModules();
            _listener = new StartupBreadcrumbListener();
            Logger.Listeners.Add(_listener);
        }
        catch { }
    }

    private sealed class StartupBreadcrumbListener : ILogListener
    {
        private static readonly Regex LoadingRx = new(
            @"Loading\s+\[([^\]]+)\]",
            RegexOptions.Compiled);

        private volatile bool _chainloaderDone;

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            if (!_nativeReady || _chainloaderDone || eventArgs == null) return;
            try
            {
                string src = eventArgs.Source?.SourceName;
                if (!string.Equals(src, "BepInEx", StringComparison.OrdinalIgnoreCase)) return;
                string msg = eventArgs.Data?.ToString();
                if (string.IsNullOrEmpty(msg)) return;

                var m = LoadingRx.Match(msg);
                if (m.Success)
                {
                    OdtCrash_SetBreadcrumb("plugin_awake", m.Groups[1].Value.Trim());
                }
                else if (msg.IndexOf("Chainloader startup complete", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _chainloaderDone = true;
                    OdtCrash_SetBreadcrumb("chainloader_complete", "All plugins loaded");
                    OdtCrash_RefreshModules();
                    try { Logger.Listeners.Remove(this); } catch { }
                    _listener = null;
                }
            }
            catch { }
        }

        public void Dispose()
        {
        }
    }
}
