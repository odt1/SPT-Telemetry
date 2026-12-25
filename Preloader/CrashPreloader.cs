using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Preloader.Core.Patching;

namespace OdtTelemetry.Preloader;

/// <summary>
/// Lightweight BepInEx 6 IL2CPP preloader patcher (`BepInEx/patchers/ODT-Telemetry.Preloader.dll`).
/// Runs BEFORE IL2CPPChainloader loads ANY plugin, loads OdtHangWatch.dll by explicit full path so
/// Preloader and Plugin share one module handle, opens blackbox.bin + native SetUnhandledExceptionFilter
/// crash handler (strictly never VEH/VCH so IL2CPP and CoreCLR exception handling remain untouched),
/// detects Wine/Proton, and records startup plugin breadcrumbs via public BepInEx ILogListener.
/// </summary>
[PatcherPluginInfo("com.odt.telemetry.preloader", "ODT-Telemetry Preloader", PreloaderInfo.Version)]
public sealed class CrashPreloader : BasePatcher
{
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

    public override void Initialize()
    {
        try
        {
            string pluginDir = Path.Combine(Paths.PluginPath, "ODT-Telemetry");

            // Upgrade guard (3.0.0/3.0.1 -> 3.0.2+): remove any leftover managed Newtonsoft.Json.dll
            // inside our own plugin folder BEFORE IL2CPPChainloader scans plugins, otherwise it shadows
            // BepInEx\interop\Newtonsoft.Json.dll and breaks Fika.Core and Harmony patches.
            try
            {
                string staleNewtonsoft = Path.Combine(pluginDir, "Newtonsoft.Json.dll");
                if (File.Exists(staleNewtonsoft))
                {
                    try
                    {
                        File.Delete(staleNewtonsoft);
                        Log.LogWarning($"Removed obsolete '{staleNewtonsoft}' from a prior Telemetry install to prevent shadowing BepInEx\\interop\\Newtonsoft.Json.dll.");
                    }
                    catch
                    {
                        string quarantine = staleNewtonsoft + ".obsolete";
                        File.Move(staleNewtonsoft, quarantine, overwrite: true);
                        Log.LogWarning($"Quarantined obsolete '{staleNewtonsoft}' -> '{quarantine}' to prevent shadowing BepInEx\\interop\\Newtonsoft.Json.dll.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.LogError($"Found obsolete '{Path.Combine(pluginDir, "Newtonsoft.Json.dll")}' and could not remove it automatically ({ex.Message}). Please delete it manually.");
            }

            string dllPath = Path.Combine(pluginDir, "OdtHangWatch.dll");
            if (!File.Exists(dllPath))
            {
                // Silently no-op if user deleted the plugin folder while leaving the preloader behind.
                return;
            }

            if (LoadLibraryW(dllPath) == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Log.LogWarning($"Failed to load OdtHangWatch.dll (Win32={err}): {dllPath}");
                return;
            }

            string capturesDir = Path.Combine(pluginDir, "captures");
            Directory.CreateDirectory(capturesDir);
            string blackboxPath = Path.Combine(pluginDir, $"blackbox_{Environment.ProcessId}.bin");

            int rc = OdtCrash_Init(capturesDir, blackboxPath, 0u);
            if (rc == 0)
            {
                _nativeReady = true;
                OdtCrash_SetBreadcrumb("preloader_init", "BepInEx 6 IL2CPP preloader initialized");
                Log.LogInfo("Crash watchdog + blackbox.bin armed (early boot).");
            }
        }
        catch (Exception ex)
        {
            _nativeReady = false;
            Log.LogWarning($"Preloader init skipped: {ex.Message}");
        }
    }

    public override void Finalizer()
    {
        if (!_nativeReady) return;
        try
        {
            OdtCrash_SetBreadcrumb("chainloader_start", "Starting BepInEx 6 IL2CPP plugin chainloader");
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

        public LogLevel LogLevelFilter => LogLevel.All;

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
                    OdtCrash_SetBreadcrumb("plugin_load", m.Groups[1].Value.Trim());
                }
                else if (msg.IndexOf("Chainloader startup complete", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _chainloaderDone = true;
                    OdtCrash_SetBreadcrumb("chainloader_complete", "All IL2CPP plugins loaded");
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
