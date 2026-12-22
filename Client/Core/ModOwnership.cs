using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx.Unity.IL2CPP;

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
    private sealed class CacheSnapshot
    {
        public readonly int PluginCount;
        public readonly Dictionary<string, (string Guid, string Name, string AssemblyName)> ByAssembly;
        public readonly Dictionary<string, (string Guid, string Name)> ByNativeDll;

        public CacheSnapshot(
            int pluginCount,
            Dictionary<string, (string Guid, string Name, string AssemblyName)> byAssembly,
            Dictionary<string, (string Guid, string Name)> byNativeDll)
        {
            PluginCount = pluginCount;
            ByAssembly = byAssembly;
            ByNativeDll = byNativeDll;
        }
    }

    private static readonly object CacheLock = new();
    private static CacheSnapshot _snapshot = new(
        -1,
        new Dictionary<string, (string Guid, string Name, string AssemblyName)>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, (string Guid, string Name)>(StringComparer.OrdinalIgnoreCase));

    private static CacheSnapshot GetSnapshot()
    {
        var plugins = IL2CPPChainloader.Instance?.Plugins;
        int count = plugins?.Count ?? 0;
        var snap = Volatile.Read(ref _snapshot);
        if (snap.PluginCount == count) return snap;

        lock (CacheLock)
        {
            plugins = IL2CPPChainloader.Instance?.Plugins;
            count = plugins?.Count ?? 0;
            snap = _snapshot;
            if (snap.PluginCount == count) return snap;

            var byAsm = new Dictionary<string, (string Guid, string Name, string AssemblyName)>(StringComparer.OrdinalIgnoreCase);
            var byNative = new Dictionary<string, (string Guid, string Name)>(StringComparer.OrdinalIgnoreCase);

            // Telemetry's own native helper (plugin subfolder scan maps companion native DLLs automatically)
            byNative["OdtHangWatch.dll"] = (ModInfo.Guid, ModInfo.Name);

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
                        // Reference check avoids UnityEngine.Object.op_Inequality returning false on plugins that Destroy(this) in Awake.
                        object rawInst = info?.Instance;
                        if (rawInst != null)
                        {
                            asmName = rawInst.GetType().Assembly.GetName().Name;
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

            snap = new CacheSnapshot(count, byAsm, byNative);
            Volatile.Write(ref _snapshot, snap);
            return snap;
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
        int comma = clean.IndexOf(',');
        if (comma > 0)
        {
            clean = clean.Substring(0, comma).Trim();
        }
        if (clean.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean.Substring(0, clean.Length - 4);
        }

        var snap = GetSnapshot();
        if (snap.ByAssembly.TryGetValue(clean, out var plug))
        {
            return new ModOwnerInfo(plug.Guid, plug.Name, plug.AssemblyName, "plugin");
        }

        if (IsFrameworkAssembly(clean)) return new ModOwnerInfo(null, null, clean, "framework");
        if (IsRuntimeAssembly(clean)) return new ModOwnerInfo(null, null, clean, "runtime");
        if (IsUnityAssembly(clean)) return new ModOwnerInfo(null, null, clean, "unity");
        if (IsGameAssembly(clean)) return new ModOwnerInfo(null, null, clean, "game");

        return new ModOwnerInfo(null, null, clean, "other");
    }

    internal static ModOwnerInfo ResolveNativeModule(string moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName))
        {
            return new ModOwnerInfo(null, null, null, "native");
        }

        string clean = moduleName.Trim();
        var snap = GetSnapshot();
        if (snap.ByNativeDll.TryGetValue(clean, out var plug))
        {
            return new ModOwnerInfo(plug.Guid, plug.Name, clean, "plugin");
        }

        if (clean.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase))
        {
            return new ModOwnerInfo(null, null, clean, "game");
        }

        if (clean.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("clrjit.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("hostfxr.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("hostpolicy.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase))
        {
            return new ModOwnerInfo(null, null, clean, "runtime");
        }

        if (clean.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("EscapeFromTarkov.exe", StringComparison.OrdinalIgnoreCase))
        {
            return new ModOwnerInfo(null, null, clean, "engine");
        }

        if (clean.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("version.dll", StringComparison.OrdinalIgnoreCase))
        {
            return new ModOwnerInfo(null, null, clean, "framework");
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
            || name.Equals("GameAssembly", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RenderStack", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CoreServices", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GlobalEvents", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PlayerEnums", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ObjectCulling", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PoolTools", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ProfilingTools", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CommonAssets", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ItemComponent.Types", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Comfort", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Comfort.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("PerfectCulling", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("AnimationSystem.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("FastAnimatorController.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Diz.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("bsg.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("EFT.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("com.nvidia.reflex", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("Il2Cpp", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("Il2CppInterop", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Il2Cppmscorlib", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Il2CppSystem", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("Il2CppSystem.", StringComparison.OrdinalIgnoreCase))
            || name.StartsWith("Sirenix.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UnityAsyncOperationsExtensions", StringComparison.OrdinalIgnoreCase)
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
            || name.Equals("Il2Cppmscorlib", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Il2CppSystem", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Il2CppSystem.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || name.Equals("System", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFrameworkAssembly(string name)
    {
        return name.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("BepInEx.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Il2CppInterop", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("SPTushonka.", StringComparison.OrdinalIgnoreCase)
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
