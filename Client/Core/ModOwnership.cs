using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Bootstrap;

namespace OdtTelemetry.Core;

internal readonly struct ModOwnerInfo
{
    public readonly string ModGuid;
    public readonly string ModName;
    public readonly string AssemblyName;
    public readonly string Category; // "plugin", "game", "unity", "engine", "gpu_driver", "os", "runtime", "framework", "native", "other"

    public ModOwnerInfo(string modGuid, string modName, string assemblyName, string category)
    {
        ModGuid = modGuid;
        ModName = modName;
        AssemblyName = assemblyName;
        Category = category;
    }

    public bool IsPlugin => string.Equals(Category, "plugin", StringComparison.Ordinal) && !string.IsNullOrEmpty(ModGuid);
}

// Cached Assembly / native-DLL -> BepInEx Plugin GUID ownership resolver shared across
// HangWatchdog (CPU stack attribution), RenderShadowsDomain (GPU hooks/cameras),
// UiDiagDomain (Canvas ownership), CoreDomain (mods snapshot), and SurgicalProbeRunner (probe mods).
internal static class ModOwnership
{
    private static readonly object CacheLock = new();
    private static int _cachedPluginCount = -1;
    private static Dictionary<string, (string Guid, string Name, string AssemblyName)> _byAssembly =
        new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, (string Guid, string Name)> _byNativeDll =
        new(StringComparer.OrdinalIgnoreCase);

    private static void EnsureFresh()
    {
        var plugins = Chainloader.PluginInfos;
        int count = plugins?.Count ?? 0;
        if (count == _cachedPluginCount && count > 0) return;

        lock (CacheLock)
        {
            plugins = Chainloader.PluginInfos;
            count = plugins?.Count ?? 0;
            if (count == _cachedPluginCount && count > 0) return;

            var byAsm = new Dictionary<string, (string Guid, string Name, string AssemblyName)>(StringComparer.OrdinalIgnoreCase);
            var byNative = new Dictionary<string, (string Guid, string Name)>(StringComparer.OrdinalIgnoreCase);

            // Known companion native DLL mappings
            byNative["EngineFixesNative.dll"] = ("com.odt.enginefixes", "ODT-EngineFixes");
            byNative["SmoothieNative.dll"] = ("com.tominocz.smoothie", "Smoothie");
            byNative["OdtHangWatch.dll"] = (ModInfo.Guid, ModInfo.Name);
            byNative["OdtAllocProf.dll"] = (ModInfo.Guid, ModInfo.Name);

            if (plugins != null)
            {
                string pluginRoot = null;
                try { pluginRoot = Path.GetFullPath(BepInEx.Paths.PluginPath); } catch { }

                foreach (var kv in plugins)
                {
                    var info = kv.Value;
                    string guid = info?.Metadata?.GUID ?? kv.Key;
                    string name = info?.Metadata?.Name ?? guid;

                    string asmName = null;
                    try
                    {
                        if (info?.Instance != null)
                        {
                            asmName = info.Instance.GetType().Assembly.GetName().Name;
                        }
                    }
                    catch { }

                    if (string.IsNullOrEmpty(asmName) && !string.IsNullOrEmpty(info?.Location))
                    {
                        try { asmName = Path.GetFileNameWithoutExtension(info.Location); } catch { }
                    }

                    if (!string.IsNullOrEmpty(asmName) && !byAsm.ContainsKey(asmName))
                    {
                        byAsm[asmName] = (guid, name, asmName);
                    }

                    // Map sibling native DLLs sitting inside a plugin's own dedicated subfolder.
                    if (!string.IsNullOrEmpty(info?.Location))
                    {
                        try
                        {
                            string dir = Path.GetDirectoryName(Path.GetFullPath(info.Location));
                            if (!string.IsNullOrEmpty(dir) &&
                                !string.Equals(dir.TrimEnd('\\', '/'), (pluginRoot ?? string.Empty).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
                                Directory.Exists(dir))
                            {
                                foreach (string dll in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
                                {
                                    string fname = Path.GetFileName(dll);
                                    if (!string.IsNullOrEmpty(fname) && !byNative.ContainsKey(fname))
                                    {
                                        byNative[fname] = (guid, name);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            _byAssembly = byAsm;
            _byNativeDll = byNative;
            _cachedPluginCount = count;
        }
    }

    internal static ModOwnerInfo ResolveType(Type type)
    {
        if (type == null) return new ModOwnerInfo(null, null, null, "other");
        string asmName = null;
        try { asmName = type.Assembly?.GetName()?.Name; } catch { }
        return ResolveAssemblyName(asmName);
    }

    internal static ModOwnerInfo ResolveAssembly(Assembly asm)
    {
        if (asm == null) return new ModOwnerInfo(null, null, null, "other");
        string asmName = null;
        try { asmName = asm.GetName()?.Name; } catch { }
        return ResolveAssemblyName(asmName);
    }

    internal static ModOwnerInfo ResolveAssemblyName(string assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return new ModOwnerInfo(null, null, null, "other");
        }

        string clean = assemblyName.Trim();
        if (clean.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean.Substring(0, clean.Length - 4);
        }

        EnsureFresh();
        if (_byAssembly.TryGetValue(clean, out var plug))
        {
            return new ModOwnerInfo(plug.Guid, plug.Name, plug.AssemblyName, "plugin");
        }

        if (IsGameAssembly(clean)) return new ModOwnerInfo(null, null, clean, "game");
        if (IsUnityAssembly(clean)) return new ModOwnerInfo(null, null, clean, "unity");
        if (IsRuntimeAssembly(clean)) return new ModOwnerInfo(null, null, clean, "runtime");
        if (IsFrameworkAssembly(clean)) return new ModOwnerInfo(null, null, clean, "framework");

        return new ModOwnerInfo(null, null, clean, "other");
    }

    internal static ModOwnerInfo ResolveNativeModule(string moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName))
        {
            return new ModOwnerInfo(null, null, null, "native");
        }

        string clean = moduleName.Trim();
        EnsureFresh();
        if (_byNativeDll.TryGetValue(clean, out var plug))
        {
            return new ModOwnerInfo(plug.Guid, plug.Name, clean, "plugin");
        }

        if (clean.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("EscapeFromTarkov.exe", StringComparison.OrdinalIgnoreCase))
        {
            return new ModOwnerInfo(null, null, clean, "engine");
        }

        if (clean.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("KERNELBASE.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("win32u.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("user32.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("ucrtbase.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("msvcrt.dll", StringComparison.OrdinalIgnoreCase))
        {
            return new ModOwnerInfo(null, null, clean, "os");
        }

        if (IsGpuDriverModule(clean))
        {
            return new ModOwnerInfo(null, null, clean, "gpu_driver");
        }

        return new ModOwnerInfo(null, null, clean, "native");
    }

    internal static bool IsThirdPartyPluginAssembly(string assemblyName)
    {
        var owner = ResolveAssemblyName(assemblyName);
        if (!owner.IsPlugin) return false;
        return !string.Equals(owner.ModGuid, ModInfo.Guid, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGameAssembly(string name)
    {
        return name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Assembly-CSharp-firstpass", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Comfort", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CommonAssets", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ItemComponent.Types", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Diz.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("bsg.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("EFT.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NLog", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnityAssembly(string name)
    {
        return name.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRuntimeAssembly(string name)
    {
        return name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || name.Equals("System", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFrameworkAssembly(string name)
    {
        return name.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("BepInEx.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("0Harmony", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MonoMod", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("spt-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("SPT.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGpuDriverModule(string name)
    {
        return name.Equals("d3d11.dll", StringComparison.OrdinalIgnoreCase)
            || name.Equals("dxgi.dll", StringComparison.OrdinalIgnoreCase)
            || name.Equals("d3d12.dll", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nvwgf2um", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nvldumdx", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nvgpucomp", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nvngx", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nvapi", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("amdxc", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("atidxx", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("atiuxp", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("igd10", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("igd12", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("igc64", StringComparison.OrdinalIgnoreCase);
    }
}
