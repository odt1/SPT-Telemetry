using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.EnvironmentEffect;
using EFT.Settings;
using EFT.Settings.Graphics;
using EFT.Weather;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Koenigz.PerfectCulling.EFT;
using OdtTelemetry.Core;
using RenderStackStructure.Core;
using RenderStackStructure.DistantShadowsStructure;
using RenderStackStructure.HiZGpuCullingStructure;
using RenderStackStructure.PbrSkyStructure;
using RenderStackStructure.SsrStructure;
using RenderStackStructure.Volumes;
using UnityEngine;
using UnityEngine.Rendering;

namespace OdtTelemetry.Domains;

internal sealed class RenderStackDomain : ITelemetryDomain
{
    private const string SingleCascadeKeyword = "SHADOWS_SINGLE_CASCADE_EFT";
    private const string SplitSpheresDisabledKeyword = "SHADOWS_SPLIT_SPHERES_EFT_DISABLED";
    private const string UseGaussDistributionKeyword = "USE_GAUSS_DISTRIBUTION";

    private static readonly CameraEvent[] AllCameraEvents =
        (CameraEvent[])Enum.GetValues(typeof(CameraEvent));
    private static readonly LightEvent[] AllLightEvents =
        (LightEvent[])Enum.GetValues(typeof(LightEvent));

    private static readonly Dictionary<Type, string[]> CameraScriptHookCache = new();

    private static readonly HashSet<string> SupportedEftRenderTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "eft:SunLight.shadows",
        "eft:SunLight.shadowResolution",
        "eft:SunLight.intensity",
        "eft:DistantShadow.enabled",
        "eft:Weather.CloudDensity",
        "eft:Weather.Fog",
        "eft:Weather.Rain",
        "eft:Weather.WindMagnitude",
        "eft:Weather.Hour"
    };

    // Weather lock state (restored on unlock or shutdown)
    private bool _weatherLocked;
    private bool _hourModifiedWhileLocked;
    private SavedWeatherState _savedWeatherLock;
    private bool _wasInRaid;

    // Optional SunLight.intensity override guard against PbrSky/TOD_Sky LateUpdate overwrite
    private float? _sunIntensityOverride;
    private bool _preCullHooked;
    private Camera.CameraCallback _preCullCallback;

    public string Name => "renderstack";

    public void Register(TelemetryRegistry registry)
    {
        // Note: UnityQualityMutator ("unity:QualitySettings.*") is registered in CoreDomain.
        registry.RegisterMutator(new EftRenderMutator(this));

        registry.RegisterSnapshot("shadows", SnapshotShadows);
        registry.RegisterSnapshot("scene", SnapshotScene);

        registry.RegisterAction("weather", "set", ActionWeatherSet);
        registry.RegisterAction("weather", "lock", ActionWeatherLock);

        registry.RegisterProbePreset("shadow_hooks", CreateShadowHooksProbe);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);
        if (_wasInRaid && !inRaid)
        {
            _weatherLocked = false;
            _savedWeatherLock = null;
            _hourModifiedWhileLocked = false;
            ClearSunIntensityOverride();
        }
        _wasInRaid = inRaid;

        if (_weatherLocked && _savedWeatherLock != null && _savedWeatherLock.IsDestroyed())
        {
            _weatherLocked = false;
            _savedWeatherLock = null;
            _hourModifiedWhileLocked = false;
        }

        if (_sunIntensityOverride.HasValue && GetSunLight() == null)
        {
            ClearSunIntensityOverride();
        }

        scalars.SunAltDeg = 0f;
        scalars.SunIntensity = 0f;
        scalars.SunShadowsMode = -1;

        var activeStack = TryGetPrimaryRenderStack(allowSceneScan: false);
        var pbrSky = FindFeature<PbrSky>(activeStack);
        if (pbrSky != null)
        {
            try
            {
                float sinAlt = Mathf.Clamp(pbrSky.SunDirection.y, -1f, 1f);
                scalars.SunAltDeg = Mathf.Asin(sinAlt) * Mathf.Rad2Deg;
            }
            catch { }
            try
            {
                Light sun = pbrSky.Sun;
                if (sun != null)
                {
                    scalars.SunIntensity = sun.intensity;
                    scalars.SunShadowsMode = (int)sun.shadows;
                }
            }
            catch { }
        }
        else
        {
            ITODSky todSky = GetTodSky();
            if (todSky != null)
            {
                try
                {
                    float sinAlt = Mathf.Clamp(todSky.SunDirection.y, -1f, 1f);
                    scalars.SunAltDeg = Mathf.Asin(sinAlt) * Mathf.Rad2Deg;
                }
                catch { }
                Light light = GetTodSkyLight(todSky);
                if (light != null)
                {
                    scalars.SunIntensity = light.intensity;
                    scalars.SunShadowsMode = (int)light.shadows;
                }
            }
        }

        scalars.Clouds = 0f;
        scalars.Fog = 0f;
        scalars.Rain = 0f;
        IWeatherController wc = WeatherController.Instance;
        if (wc != null && wc.WeatherCurve != null)
        {
            scalars.Clouds = wc.WeatherCurve.Cloudiness;
            scalars.Fog = wc.WeatherCurve.Fog;
            scalars.Rain = wc.WeatherCurve.Rain;
        }
        else if (pbrSky != null)
        {
            try
            {
                scalars.Clouds = pbrSky.Cloudiness;
                scalars.Fog = pbrSky.Fogginess;
            }
            catch { }
        }

        scalars.ShadowCascades = QualitySettings.shadowCascades;
        scalars.ShadowDist = QualitySettings.shadowDistance;
        scalars.LodBias = QualitySettings.lodBias;

        scalars.Indoor = -1;
        var envMgr = EnvironmentManager.Instance;
        if (envMgr != null)
        {
            var player = gw != null ? gw.MainPlayer : null;
            if (player != null)
            {
                try
                {
                    EnvironmentType env = envMgr.GetPlayerCurrentEnvironmentType(player.Id);
                    scalars.Indoor = env == EnvironmentType.Indoor ? 1 : 0;
                }
                catch
                {
                    scalars.Indoor = envMgr.Environment == EnvironmentType.Indoor ? 1 : 0;
                }
            }
        }

        scalars.SmoothieLodSkipped = 0;
        scalars.DistantShadowRemaining = DistantShadow.ObjectsToRenderInfo;
    }

    internal void ClearRemoteOverrides()
    {
        ClearSunIntensityOverride();
        if (_weatherLocked)
        {
            try
            {
                UnlockWeatherInternal();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed restoring weather lock: {ex.Message}");
            }
        }
    }

    public void OnShutdown()
    {
        _wasInRaid = false;
        ClearRemoteOverrides();
    }

    // -------------------------------------------------------------------------
    // RenderStack discovery helpers (O(1) via CameraManagerRs, fallback to cameras)
    // -------------------------------------------------------------------------

    internal static RenderStack TryGetPrimaryRenderStack(bool allowSceneScan)
    {
        try
        {
            if (CameraManager.Exist && CameraManager.Instance != null)
            {
                var rsMgr = CameraManager.Instance.TryCast<CameraManagerRs>();
                if (rsMgr != null && rsMgr._renderStack != null)
                {
                    return rsMgr._renderStack;
                }
            }
        }
        catch { }

        try
        {
            var cams = Camera.allCameras;
            if (cams != null)
            {
                for (int i = 0; i < cams.Length; i++)
                {
                    var cam = cams[i];
                    if (cam == null) continue;
                    var beh = cam.GetComponent<RenderStackBehavior>();
                    if (beh != null && beh._renderStack != null)
                    {
                        return beh._renderStack;
                    }
                }
            }
        }
        catch { }

        if (allowSceneScan)
        {
            try
            {
                var behs = UnityEngine.Object.FindObjectsByType<RenderStackBehavior>(
                    FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < behs.Length; i++)
                {
                    var beh = behs[i];
                    if (beh != null && beh._renderStack != null)
                    {
                        return beh._renderStack;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    internal static List<RenderStack> CollectActiveRenderStacks(bool allowSceneScan)
    {
        var result = new List<RenderStack>(2);
        var seenPtrs = new HashSet<IntPtr>();

        void AddStack(RenderStack s)
        {
            if (s == null || s.Pointer == IntPtr.Zero) return;
            if (seenPtrs.Add(s.Pointer)) result.Add(s);
        }

        try
        {
            if (CameraManager.Exist && CameraManager.Instance != null)
            {
                var rsMgr = CameraManager.Instance.TryCast<CameraManagerRs>();
                if (rsMgr != null) AddStack(rsMgr._renderStack);
            }
        }
        catch { }

        try
        {
            var cams = Camera.allCameras;
            if (cams != null)
            {
                for (int i = 0; i < cams.Length; i++)
                {
                    var cam = cams[i];
                    if (cam == null) continue;
                    var beh = cam.GetComponent<RenderStackBehavior>();
                    if (beh != null) AddStack(beh._renderStack);
                }
            }
        }
        catch { }

        if (allowSceneScan)
        {
            try
            {
                var behs = UnityEngine.Object.FindObjectsByType<RenderStackBehavior>(
                    FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < behs.Length; i++)
                {
                    if (behs[i] != null) AddStack(behs[i]._renderStack);
                }
            }
            catch { }
        }

        return result;
    }

    internal static T FindFeature<T>(RenderStack stack) where T : Il2CppObjectBase
    {
        if (stack == null || stack._features == null) return null;
        var list = stack._features._features;
        if (list == null) return null;
        for (int i = 0; i < list.Count; i++)
        {
            var f = list[i];
            if (f == null) continue;
            var cast = f.TryCast<T>();
            if (cast != null) return cast;
        }
        return null;
    }

    internal static string GetIl2CppRuntimeClassName(Il2CppObjectBase obj)
    {
        if (obj == null || obj.Pointer == IntPtr.Zero) return null;
        try
        {
            IntPtr klass = IL2CPP.il2cpp_object_get_class(obj.Pointer);
            if (klass == IntPtr.Zero) return obj.GetType().Name;
            IntPtr namePtr = IL2CPP.il2cpp_class_get_name(klass);
            string name = namePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(namePtr) : null;
            return string.IsNullOrEmpty(name) ? obj.GetType().Name : name;
        }
        catch
        {
            return obj.GetType().Name;
        }
    }

    // -------------------------------------------------------------------------
    // Sun intensity pre-cull guard
    // -------------------------------------------------------------------------

    private void SetSunIntensityOverride(float? value)
    {
        if (value.HasValue)
        {
            var sun = GetSunLight();
            if (sun == null)
            {
                ClearSunIntensityOverride();
                throw new InvalidOperationException("Sun light is not available (neither RenderStack PbrSky nor TOD_Sky active).");
            }
            _sunIntensityOverride = value;
            if (!_preCullHooked)
            {
                _preCullCallback ??= DelegateSupport.ConvertDelegate<Camera.CameraCallback>(
                    new Action<Camera>(OnPreCullApplySunIntensity));
                Camera.onPreCull += _preCullCallback;
                _preCullHooked = true;
            }
            sun.intensity = value.Value;
        }
        else
        {
            ClearSunIntensityOverride();
        }
    }

    private void ClearSunIntensityOverride()
    {
        _sunIntensityOverride = null;
        if (_preCullHooked && _preCullCallback != null)
        {
            try { Camera.onPreCull -= _preCullCallback; } catch { }
            _preCullHooked = false;
        }
    }

    private void OnPreCullApplySunIntensity(Camera cam)
    {
        if (!_sunIntensityOverride.HasValue) return;
        var sun = GetSunLight();
        if (sun != null)
        {
            sun.intensity = _sunIntensityOverride.Value;
        }
    }

    // -------------------------------------------------------------------------
    // Mutator: eft:SunLight.*, eft:DistantShadow.enabled, eft:Weather.*
    // -------------------------------------------------------------------------

    private sealed class SavedDistantShadowState
    {
        public DistantShadows RsDistantShadows;
        public bool RsWasEnabled;
        public DistantShadow LegacyInstance;
        public bool LegacyWasEnabled;
        public bool LegacyWasActiveAndEnabled;
    }

    private sealed class SavedWeatherState
    {
        public IWeatherController Controller;
        public UnityEngine.Object ControllerUnityObj;
        public bool WasDebugEnabled;
        public float CloudDensity;
        public float Fog;
        public float Rain;
        public float WindMagnitude;
        public Il2CppSystem.DateTime DebugDateTime;
        public bool HasTodDateTime;
        public Il2CppSystem.DateTime PrevTodCycleDateTime;
        public Il2CppSystem.DateTime PrevTodGameDateTime;
        public bool HasLockCurrentTime;
        public bool PrevLockCurrentTime;

        public bool IsDestroyed()
        {
            return ControllerUnityObj != null && !ControllerUnityObj;
        }
    }

    private sealed class EftRenderMutator : IMutatorHandler
    {
        private readonly RenderStackDomain _owner;

        public EftRenderMutator(RenderStackDomain owner) => _owner = owner;

        public string Prefix => "eft:";
        public string Description => "EFT 1.3.5.1 RenderStack & Weather mutator (eft:SunLight.shadows, shadowResolution, intensity; eft:DistantShadow.enabled; eft:Weather.CloudDensity, Fog, Rain, WindMagnitude, Hour).";

        public bool CanHandle(string target) =>
            !string.IsNullOrEmpty(target) && SupportedEftRenderTargets.Contains(target);

        public object Get(string target)
        {
            switch (target.ToLowerInvariant())
            {
                case "eft:sunlight.shadows":
                    return RequireSunLight().shadows;
                case "eft:sunlight.shadowresolution":
                    return RequireSunLight().shadowResolution;
                case "eft:sunlight.intensity":
                    return RequireSunLight().intensity;
                case "eft:distantshadow.enabled":
                {
                    var rsDs = FindFeature<DistantShadows>(TryGetPrimaryRenderStack(allowSceneScan: true));
                    var legacyDs = rsDs == null ? FindLegacyDistantShadow(allowSceneFallback: true) : null;
                    if (rsDs == null && legacyDs == null)
                    {
                        throw new InvalidOperationException("Neither RenderStack DistantShadows nor legacy DistantShadow is active in the current scene.");
                    }
                    return new SavedDistantShadowState
                    {
                        RsDistantShadows = rsDs,
                        RsWasEnabled = rsDs != null && rsDs.IsEnabled,
                        LegacyInstance = legacyDs,
                        LegacyWasEnabled = legacyDs != null && legacyDs.enabled,
                        LegacyWasActiveAndEnabled = legacyDs != null && legacyDs.isActiveAndEnabled
                    };
                }
                case "eft:weather.clouddensity":
                case "eft:weather.fog":
                case "eft:weather.rain":
                case "eft:weather.windmagnitude":
                case "eft:weather.hour":
                    return SnapshotWeatherState(RequireWeatherController());
                default:
                    throw new ArgumentException($"Unsupported EFT render target '{target}'.");
            }
        }

        public object GetDisplayValue(string target)
        {
            switch (target.ToLowerInvariant())
            {
                case "eft:distantshadow.enabled":
                {
                    var st = (SavedDistantShadowState)Get(target);
                    return st.RsDistantShadows != null ? st.RsWasEnabled : st.LegacyWasEnabled;
                }
                case "eft:weather.clouddensity":
                    return ((SavedWeatherState)Get(target)).CloudDensity;
                case "eft:weather.fog":
                    return ((SavedWeatherState)Get(target)).Fog;
                case "eft:weather.rain":
                    return ((SavedWeatherState)Get(target)).Rain;
                case "eft:weather.windmagnitude":
                    return ((SavedWeatherState)Get(target)).WindMagnitude;
                case "eft:weather.hour":
                {
                    var st = (SavedWeatherState)Get(target);
                    var dt = st.HasTodDateTime ? st.PrevTodGameDateTime : st.DebugDateTime;
                    return Math.Round(dt.Hour + (dt.Minute / 60.0) + (dt.Second / 3600.0), 3);
                }
                default:
                    return Get(target);
            }
        }

        public void Set(string target, JsonNode value)
        {
            switch (target.ToLowerInvariant())
            {
                case "eft:sunlight.shadows":
                    RequireSunLight().shadows = (LightShadows)CoreDomain.ConvertTokenToType(value, typeof(LightShadows));
                    break;
                case "eft:sunlight.shadowresolution":
                    RequireSunLight().shadowResolution = (LightShadowResolution)CoreDomain.ConvertTokenToType(value, typeof(LightShadowResolution));
                    break;
                case "eft:sunlight.intensity":
                {
                    float intensity = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    _owner.SetSunIntensityOverride(intensity);
                    break;
                }
                case "eft:distantshadow.enabled":
                {
                    bool enable = Convert.ToBoolean(CoreDomain.ConvertTokenToType(value, typeof(bool)), CultureInfo.InvariantCulture);
                    var rsDs = FindFeature<DistantShadows>(TryGetPrimaryRenderStack(allowSceneScan: true));
                    var legacyDs = rsDs == null ? FindLegacyDistantShadow(allowSceneFallback: true) : null;
                    if (rsDs == null && legacyDs == null)
                    {
                        throw new InvalidOperationException("Neither RenderStack DistantShadows nor legacy DistantShadow is active in the current scene.");
                    }
                    if (rsDs != null) rsDs.IsEnabled = enable;
                    if (legacyDs != null) SetLegacyDistantShadowEnabledSafe(legacyDs, enable);
                    break;
                }
                case "eft:weather.clouddensity":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.CloudDensity = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    wc.UpdateComponents();
                    ForceSunRecalculateNextFrame();
                    break;
                }
                case "eft:weather.fog":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.Fog = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    wc.UpdateComponents();
                    break;
                }
                case "eft:weather.rain":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.Rain = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    wc.UpdateComponents();
                    break;
                }
                case "eft:weather.windmagnitude":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.WindMagnitude = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    wc.UpdateComponents();
                    break;
                }
                case "eft:weather.hour":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    float hour = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    ApplyHourChange(wc, hour);
                    if (_owner._weatherLocked)
                    {
                        _owner._hourModifiedWhileLocked = true;
                    }
                    break;
                }
                default:
                    throw new ArgumentException($"Unsupported EFT render target '{target}'.");
            }
        }

        public void Restore(string target, object savedState)
        {
            switch (target.ToLowerInvariant())
            {
                case "eft:sunlight.shadows":
                {
                    var sun = GetSunLight();
                    if (sun != null && savedState is LightShadows ls) sun.shadows = ls;
                    break;
                }
                case "eft:sunlight.shadowresolution":
                {
                    var sun = GetSunLight();
                    if (sun != null && savedState is LightShadowResolution lsr) sun.shadowResolution = lsr;
                    break;
                }
                case "eft:sunlight.intensity":
                {
                    _owner.ClearSunIntensityOverride();
                    var sun = GetSunLight();
                    if (sun != null && savedState is float inten) sun.intensity = inten;
                    break;
                }
                case "eft:distantshadow.enabled":
                {
                    if (savedState is SavedDistantShadowState s)
                    {
                        if (s.RsDistantShadows != null)
                        {
                            try { s.RsDistantShadows.IsEnabled = s.RsWasEnabled; } catch { }
                        }
                        if (s.LegacyInstance != null)
                        {
                            if (!s.LegacyWasEnabled)
                                SetLegacyDistantShadowEnabledSafe(s.LegacyInstance, false);
                            else if (s.LegacyWasActiveAndEnabled && s.LegacyInstance.gameObject.activeInHierarchy)
                                SetLegacyDistantShadowEnabledSafe(s.LegacyInstance, true);
                            else
                                s.LegacyInstance.enabled = s.LegacyWasEnabled;
                        }
                    }
                    break;
                }
                case "eft:weather.clouddensity":
                case "eft:weather.fog":
                case "eft:weather.rain":
                case "eft:weather.windmagnitude":
                case "eft:weather.hour":
                {
                    if (savedState is SavedWeatherState sw)
                    {
                        RestoreWeatherState(sw, restoreHour: string.Equals(target, "eft:Weather.Hour", StringComparison.OrdinalIgnoreCase));
                    }
                    break;
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Snapshots: shadows, scene
    // -------------------------------------------------------------------------

    private sealed class LayerCensusBucket
    {
        public int Count;
        public int ShadowsOnly;
        public int InLodGroup;
        public int InPerfectCulling;
        public int VisibleNow;
    }

    private sealed class OffenderBucket
    {
        public string Name;
        public int Layer;
        public string Mode;
        public string Shader;
        public int Count;
        public int InLodGroup;
        public int InPerfectCulling;
        public float SumBoundsMax;
    }

    private sealed class ShaderBucket
    {
        public string Shader;
        public int Count;
        public int ShadowsOnly;
        public int VisibleNow;
        public int MinRenderQueue = int.MaxValue;
        public int MaxRenderQueue = int.MinValue;
    }

    private object SnapshotShadows(Dictionary<string, string> query)
    {
        bool fastMode = IsTruthy(query, "fast");
        bool includeInactiveLights = !fastMode || IsTruthy(query, "include_inactive_lights");

        var refPos = GetReferencePosition();
        var activeStack = TryGetPrimaryRenderStack(allowSceneScan: !fastMode);
        var pbrSky = FindFeature<PbrSky>(activeStack);
        var todSky = GetTodSky();
        var sunLight = (pbrSky != null && pbrSky.Sun != null) ? pbrSky.Sun : GetTodSkyLight(todSky);
        var envMgr = EnvironmentManager.Instance;
        var rsDs = FindFeature<DistantShadows>(activeStack);
        var legacyDs = rsDs == null ? FindLegacyDistantShadow(allowSceneFallback: !fastMode) : null;

        // 1. Directional sun/moon light state (RenderStack PbrSky preferred, TOD_Sky fallback)
        object sunState = BuildSunState(pbrSky, todSky, sunLight);

        // 2. QualitySettings shadow configuration
        var qualityState = new
        {
            shadows = QualitySettings.shadows.ToString(),
            shadow_resolution = QualitySettings.shadowResolution.ToString(),
            shadow_cascades = QualitySettings.shadowCascades,
            shadow_cascade_2_split = QualitySettings.shadowCascade2Split,
            shadow_cascade_4_split = new
            {
                x = QualitySettings.shadowCascade4Split.x,
                y = QualitySettings.shadowCascade4Split.y,
                z = QualitySettings.shadowCascade4Split.z
            },
            shadow_distance = QualitySettings.shadowDistance,
            shadow_projection = QualitySettings.shadowProjection.ToString(),
            shadow_near_plane_offset = QualitySettings.shadowNearPlaneOffset,
            shadowmask_mode = QualitySettings.shadowmaskMode.ToString(),
            lod_bias = QualitySettings.lodBias,
            maximum_lod_level = QualitySettings.maximumLODLevel,
            pixel_light_count = QualitySettings.pixelLightCount,
            v_sync_count = QualitySettings.vSyncCount,
            kw_single_cascade_eft = Shader.IsKeywordEnabled(SingleCascadeKeyword),
            kw_split_spheres_disabled = Shader.IsKeywordEnabled(SplitSpheresDisabledKeyword),
            env_long_shadows_correction = envMgr != null ? (bool?)envMgr.EnableLongShadowsCorrection : null,
            env_outdoor_shadow_distance = envMgr != null ? (float?)envMgr.OutdoorShadowDistance : null,
            env_indoor = envMgr != null ? envMgr.Environment.ToString() : null
        };

        // 3. DistantShadow state (RenderStack DistantShadows + legacy DistantShadow)
        object distantShadowState = BuildDistantShadowState(rsDs, legacyDs);

        // 4. All Lights
        var allLights = UnityEngine.Object.FindObjectsByType<Light>(
            includeInactiveLights ? FindObjectsInactive.Include : FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);
        var localShadowLights = new List<(float Dist, object Info)>();
        var inactiveDefaultMaskLights = new List<object>();
        int totalLightsIncludingInactive = 0;
        int totalActiveLights = 0;
        int inactiveLightsCount = 0;
        int inactiveDefaultMaskCount = 0;
        uint combinedActiveShadowMask = 0u;
        uint combinedAllShadowMask = 0u;
        uint combinedAllLightsMask = 0u;

        if (sunLight != null && sunLight.enabled && sunLight.gameObject.activeInHierarchy)
        {
            combinedActiveShadowMask |= unchecked((uint)sunLight.cullingMask);
        }

        IntPtr sunPtr = sunLight != null ? sunLight.Pointer : IntPtr.Zero;
        for (int i = 0; i < allLights.Length; i++)
        {
            var l = allLights[i];
            if (l == null) continue;
            totalLightsIncludingInactive++;
            uint mask = unchecked((uint)l.cullingMask);
            combinedAllLightsMask |= mask;
            bool isShadowCaster = l.shadows != LightShadows.None || l.type == LightType.Directional;
            if (isShadowCaster) combinedAllShadowMask |= mask;

            bool isActive = l.enabled && l.gameObject.activeInHierarchy;
            if (!isActive)
            {
                inactiveLightsCount++;
                if (l.cullingMask == -1)
                {
                    inactiveDefaultMaskCount++;
                    if (inactiveDefaultMaskLights.Count < 10)
                    {
                        inactiveDefaultMaskLights.Add(new
                        {
                            name = l.name,
                            path = CoreDomain.GetTransformPath(l.transform),
                            type = l.type.ToString(),
                            shadows = l.shadows.ToString(),
                            enabled = l.enabled,
                            active_in_hierarchy = l.gameObject.activeInHierarchy,
                            culling_mask = l.cullingMask
                        });
                    }
                }
                continue;
            }

            totalActiveLights++;
            if (isShadowCaster) combinedActiveShadowMask |= mask;
            if (sunPtr != IntPtr.Zero && l.Pointer == sunPtr) continue;
            if (l.shadows == LightShadows.None) continue;

            float dist = Vector3.Distance(refPos, l.transform.position);
            localShadowLights.Add((dist, new
            {
                name = l.name,
                path = CoreDomain.GetTransformPath(l.transform),
                type = l.type.ToString(),
                shadows = l.shadows.ToString(),
                shadow_resolution = l.shadowResolution.ToString(),
                intensity = Math.Round(l.intensity, 3),
                range = Math.Round(l.range, 2),
                spot_angle = Math.Round(l.spotAngle, 1),
                culling_mask = l.cullingMask,
                distance_m = Math.Round(dist, 2),
                command_buffer_count = l.commandBufferCount,
                command_buffers = InspectLightCommandBuffers(l)
            }));
        }
        localShadowLights.Sort((a, b) => a.Dist.CompareTo(b.Dist));

        if (fastMode)
        {
            return new
            {
                fast_mode = true,
                sun = sunState,
                quality = qualityState,
                distant_shadow = distantShadowState,
                lights = new
                {
                    total_lights_including_inactive = includeInactiveLights ? totalLightsIncludingInactive : (int?)null,
                    total_active_lights = totalActiveLights,
                    inactive_lights_count = includeInactiveLights ? inactiveLightsCount : (int?)null,
                    inactive_default_mask_count = includeInactiveLights ? inactiveDefaultMaskCount : (int?)null,
                    combined_active_shadow_mask = $"0x{combinedActiveShadowMask:X8}",
                    combined_all_shadow_mask = includeInactiveLights ? $"0x{combinedAllShadowMask:X8}" : null,
                    combined_all_lights_mask = includeInactiveLights ? $"0x{combinedAllLightsMask:X8}" : null,
                    inactive_default_mask_lights = inactiveDefaultMaskLights,
                    local_shadow_casting_count = localShadowLights.Count,
                    local_shadow_lights = localShadowLights.Select(x => x.Info).ToArray()
                },
                shadow_caster_census = new
                {
                    skipped_in_fast_replay = true,
                    note = "Full per-renderer shadow caster census is skipped during F10 replay; query /snapshot/shadows for the complete census."
                }
            };
        }

        // 5. Shadow Caster Census across active Renderers (using IntPtr sets for IL2CPP identity)
        var lodRendererPtrs = new HashSet<IntPtr>();
        var lodGroups = UnityEngine.Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        for (int i = 0; i < lodGroups.Length; i++)
        {
            var lg = lodGroups[i];
            if (lg == null) continue;
            var lods = lg.GetLODs();
            if (lods == null) continue;
            for (int j = 0; j < lods.Length; j++)
            {
                var arr = lods[j].renderers;
                if (arr == null) continue;
                for (int k = 0; k < arr.Length; k++)
                {
                    if (arr[k] != null) lodRendererPtrs.Add(arr[k].Pointer);
                }
            }
        }

        var pcRendererPtrs = new HashSet<IntPtr>();
        var crossGroups = PerfectCullingCrossSceneGroup.AllCrossGroups;
        if (crossGroups != null)
        {
            for (int i = 0; i < crossGroups.Count; i++)
            {
                var grp = crossGroups[i];
                if (grp == null || grp.bakeGroups == null) continue;
                for (int j = 0; j < grp.bakeGroups.Length; j++)
                {
                    var bg = grp.bakeGroups[j];
                    if (bg?.renderers == null) continue;
                    for (int k = 0; k < bg.renderers.Length; k++)
                    {
                        if (bg.renderers[k] != null) pcRendererPtrs.Add(bg.renderers[k].Pointer);
                    }
                }
            }
        }

        var renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        var layerBuckets = new LayerCensusBucket[32];
        for (int i = 0; i < 32; i++) layerBuckets[i] = new LayerCensusBucket();

        int totalActiveRenderers = 0;
        int totalShadowCasters = 0;
        int visibleShadowCasters = 0;
        int modeOn = 0, modeTwoSided = 0, modeShadowsOnly = 0;
        int inLodCount = 0, inPcCount = 0, inBothCount = 0;
        int distUnder15 = 0, dist15To30 = 0, dist30To60 = 0, dist60To120 = 0, distOver120 = 0;
        int sizeUnder02 = 0, size02To05 = 0, size05To2 = 0, size2To10 = 0, sizeOver10 = 0;

        var byRendererType = new Dictionary<string, int>(StringComparer.Ordinal);
        var byOffender = new Dictionary<string, OffenderBucket>(StringComparer.Ordinal);
        var byShader = new Dictionary<string, ShaderBucket>(StringComparer.Ordinal);

        for (int i = 0; i < renderers.Length; i++)
        {
            var r = renderers[i];
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
            totalActiveRenderers++;

            var mode = r.shadowCastingMode;
            if (mode == ShadowCastingMode.Off) continue;

            totalShadowCasters++;
            bool visible = r.isVisible;
            if (visible) visibleShadowCasters++;

            switch (mode)
            {
                case ShadowCastingMode.On: modeOn++; break;
                case ShadowCastingMode.TwoSided: modeTwoSided++; break;
                case ShadowCastingMode.ShadowsOnly: modeShadowsOnly++; break;
            }

            string rType = GetIl2CppRuntimeClassName(r) ?? r.GetType().Name;
            byRendererType.TryGetValue(rType, out int rTypeCount);
            byRendererType[rType] = rTypeCount + 1;

            bool inLod = lodRendererPtrs.Contains(r.Pointer);
            bool inPc = pcRendererPtrs.Contains(r.Pointer);
            if (inLod) inLodCount++;
            if (inPc) inPcCount++;
            if (inLod && inPc) inBothCount++;

            int layer = r.gameObject.layer;
            if (layer >= 0 && layer < 32)
            {
                var lb = layerBuckets[layer];
                lb.Count++;
                if (mode == ShadowCastingMode.ShadowsOnly) lb.ShadowsOnly++;
                if (inLod) lb.InLodGroup++;
                if (inPc) lb.InPerfectCulling++;
                if (visible) lb.VisibleNow++;
            }

            Bounds b = r.bounds;
            float dist = Vector3.Distance(refPos, b.center);
            if (dist < 15f) distUnder15++;
            else if (dist < 30f) dist15To30++;
            else if (dist < 60f) dist30To60++;
            else if (dist < 120f) dist60To120++;
            else distOver120++;

            Vector3 sz = b.size;
            float maxSize = Mathf.Max(sz.x, Mathf.Max(sz.y, sz.z));
            if (maxSize < 0.2f) sizeUnder02++;
            else if (maxSize < 0.5f) size02To05++;
            else if (maxSize < 2f) size05To2++;
            else if (maxSize < 10f) size2To10++;
            else sizeOver10++;

            Material sharedMat = r.sharedMaterial;
            string shaderName = (sharedMat != null && sharedMat.shader != null) ? sharedMat.shader.name : "(none)";
            int rq = sharedMat != null ? sharedMat.renderQueue : 2000;

            if (!byShader.TryGetValue(shaderName, out var sb))
            {
                sb = new ShaderBucket { Shader = shaderName };
                byShader[shaderName] = sb;
            }
            sb.Count++;
            if (mode == ShadowCastingMode.ShadowsOnly) sb.ShadowsOnly++;
            if (visible) sb.VisibleNow++;
            if (rq < sb.MinRenderQueue) sb.MinRenderQueue = rq;
            if (rq > sb.MaxRenderQueue) sb.MaxRenderQueue = rq;

            string objName = r.gameObject.name;
            string modeStr = mode.ToString();
            string offenderKey = $"{layer}|{modeStr}|{objName}";
            if (!byOffender.TryGetValue(offenderKey, out var ob))
            {
                ob = new OffenderBucket { Name = objName, Layer = layer, Mode = modeStr, Shader = shaderName };
                byOffender[offenderKey] = ob;
            }
            ob.Count++;
            if (inLod) ob.InLodGroup++;
            if (inPc) ob.InPerfectCulling++;
            ob.SumBoundsMax += maxSize;
        }

        var layerSummary = new List<object>();
        for (int i = 0; i < 32; i++)
        {
            var lb = layerBuckets[i];
            if (lb.Count == 0 && i != 0 && i != 15 && i != 21 && i != 26 && i != 31) continue;
            layerSummary.Add(new
            {
                layer = i,
                name = LayerMask.LayerToName(i),
                count = lb.Count,
                shadows_only = lb.ShadowsOnly,
                in_lod_group = lb.InLodGroup,
                in_perfect_culling = lb.InPerfectCulling,
                visible_now = lb.VisibleNow
            });
        }

        return new
        {
            sun = sunState,
            quality = qualityState,
            distant_shadow = distantShadowState,
            lights = new
            {
                total_lights_including_inactive = totalLightsIncludingInactive,
                total_active_lights = totalActiveLights,
                inactive_lights_count = inactiveLightsCount,
                inactive_default_mask_count = inactiveDefaultMaskCount,
                combined_active_shadow_mask = $"0x{combinedActiveShadowMask:X8}",
                combined_all_shadow_mask = $"0x{combinedAllShadowMask:X8}",
                combined_all_lights_mask = $"0x{combinedAllLightsMask:X8}",
                inactive_default_mask_lights = inactiveDefaultMaskLights,
                local_shadow_casting_count = localShadowLights.Count,
                local_shadow_lights = localShadowLights.Select(x => x.Info).ToArray()
            },
            shadow_caster_census = new
            {
                reference_pos = new { x = Math.Round(refPos.x, 2), y = Math.Round(refPos.y, 2), z = Math.Round(refPos.z, 2) },
                total_active_renderers = totalActiveRenderers,
                total_shadow_casters = totalShadowCasters,
                visible_shadow_casters = visibleShadowCasters,
                by_mode = new { on = modeOn, two_sided = modeTwoSided, shadows_only = modeShadowsOnly },
                by_renderer_type = byRendererType,
                membership = new
                {
                    lod_group_count_in_scene = lodGroups.Length,
                    perfect_culling_cross_groups = crossGroups?.Count ?? 0,
                    in_lod_group = inLodCount,
                    in_perfect_culling = inPcCount,
                    in_both = inBothCount,
                    in_neither = totalShadowCasters - inLodCount - inPcCount + inBothCount
                },
                by_distance = new
                {
                    lt_15m = distUnder15,
                    m_15_30 = dist15To30,
                    m_30_60 = dist30To60,
                    m_60_120 = dist60To120,
                    gte_120m = distOver120
                },
                by_bounds_max_size = new
                {
                    lt_0_2m = sizeUnder02,
                    m_0_2_0_5 = size02To05,
                    m_0_5_2 = size05To2,
                    m_2_10 = size2To10,
                    gte_10m = sizeOver10
                },
                by_layer = layerSummary,
                top_offenders = byOffender.Values
                    .OrderByDescending(o => o.Count)
                    .Take(35)
                    .Select(o => new
                    {
                        name = o.Name,
                        count = o.Count,
                        layer = o.Layer,
                        layer_name = LayerMask.LayerToName(o.Layer),
                        mode = o.Mode,
                        shader = o.Shader,
                        avg_bounds_max_m = Math.Round(o.SumBoundsMax / Math.Max(1, o.Count), 3),
                        in_lod_group = o.InLodGroup,
                        in_perfect_culling = o.InPerfectCulling
                    })
                    .ToArray(),
                top_shaders = byShader.Values
                    .OrderByDescending(s => s.Count)
                    .Take(25)
                    .Select(s => new
                    {
                        shader = s.Shader,
                        count = s.Count,
                        shadows_only = s.ShadowsOnly,
                        visible_now = s.VisibleNow,
                        min_render_queue = s.MinRenderQueue == int.MaxValue ? (int?)null : s.MinRenderQueue,
                        max_render_queue = s.MaxRenderQueue == int.MinValue ? (int?)null : s.MaxRenderQueue
                    })
                    .ToArray()
            }
        };
    }

    private object SnapshotScene(Dictionary<string, string> query)
    {
        bool fastMode = IsTruthy(query, "fast");
        var refPos = GetReferencePosition();

        // 1. Active cameras + per-mod GPU hook/resource footprint
        var cams = Camera.allCameras;
        Camera activeMainCam = Camera.main;
        IntPtr activeMainCamPtr = activeMainCam != null ? activeMainCam.Pointer : IntPtr.Zero;
        var camList = new List<object>(cams.Length);
        var modGpuCams = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var modGpuHooks = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var modGpuRtBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var modGpuNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void NoteModGpuName(ModOwnerInfo o)
        {
            if (o.IsPlugin && !modGpuNames.ContainsKey(o.ModGuid))
                modGpuNames[o.ModGuid] = o.ModName ?? o.ModGuid;
        }

        foreach (var cam in cams.OrderBy(c => c != null ? c.depth : 0f))
        {
            if (cam == null) continue;

            var cullDists = cam.layerCullDistances;
            var nonZeroCulls = new List<object>();
            if (cullDists != null)
            {
                for (int i = 0; i < cullDists.Length && i < 32; i++)
                {
                    if (cullDists[i] > 0f)
                    {
                        nonZeroCulls.Add(new
                        {
                            layer = i,
                            name = LayerMask.LayerToName(i),
                            distance = Math.Round(cullDists[i], 2)
                        });
                    }
                }
            }

            var scripts = new List<object>();
            var behaviours = cam.GetComponents<MonoBehaviour>();
            bool isBaseGameCam = (activeMainCamPtr != IntPtr.Zero && cam.Pointer == activeMainCamPtr) ||
                string.Equals(cam.name, "FPS Camera", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cam.name, "BaseOpticCamera", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cam.name, "MainMenuCamera", StringComparison.OrdinalIgnoreCase);

            if (!isBaseGameCam && behaviours != null)
            {
                for (int i = 0; i < behaviours.Length; i++)
                {
                    var mb = behaviours[i];
                    if (mb == null) continue;
                    if (string.Equals(ModOwnership.ResolveType(mb.GetType()).Category, "game", StringComparison.Ordinal))
                    {
                        isBaseGameCam = true;
                        break;
                    }
                }
            }

            string camOwnerGuid = null;
            string camOwnerAsm = null;
            ModOwnerInfo camOwnerInfo = default;
            if (behaviours != null)
            {
                for (int i = 0; i < behaviours.Length; i++)
                {
                    var mb = behaviours[i];
                    if (mb == null) continue;
                    var mbType = mb.GetType();
                    var mbOwner = ModOwnership.ResolveType(mbType);
                    if (!isBaseGameCam && mbOwner.IsPlugin && camOwnerGuid == null)
                    {
                        camOwnerGuid = mbOwner.ModGuid;
                        camOwnerAsm = mbOwner.AssemblyName;
                        camOwnerInfo = mbOwner;
                    }

                    string[] hooks = GetCameraScriptHooks(mbType);
                    if (hooks.Length == 0) continue;
                    if (mbOwner.IsPlugin && mb.enabled)
                    {
                        NoteModGpuName(mbOwner);
                        if (!modGpuHooks.TryGetValue(mbOwner.ModGuid, out var hlist))
                        {
                            hlist = new List<string>();
                            modGpuHooks[mbOwner.ModGuid] = hlist;
                        }
                        hlist.Add($"{cam.name}:{mbType.Name}({string.Join(",", hooks)})");
                    }
                    scripts.Add(new
                    {
                        type = mbType.FullName,
                        assembly = mbOwner.AssemblyName,
                        mod_guid = mbOwner.IsPlugin ? mbOwner.ModGuid : null,
                        enabled = mb.enabled,
                        hooks
                    });
                }
            }

            var cmdBuffers = new List<object>();
            for (int i = 0; i < AllCameraEvents.Length; i++)
            {
                var evt = AllCameraEvents[i];
                var cbs = cam.GetCommandBuffers(evt);
                if (cbs == null || cbs.Length == 0) continue;
                for (int j = 0; j < cbs.Length; j++)
                {
                    var cb = cbs[j];
                    if (cb == null) continue;
                    cmdBuffers.Add(new
                    {
                        camera_event = evt.ToString(),
                        name = cb.name,
                        size_bytes = cb.sizeInBytes
                    });
                }
            }

            var rt = cam.targetTexture;
            if (camOwnerGuid != null && cam.enabled)
            {
                NoteModGpuName(camOwnerInfo);
                modGpuCams.TryGetValue(camOwnerGuid, out int prevCams);
                modGpuCams[camOwnerGuid] = prevCams + 1;
                if (rt != null)
                {
                    long rtBytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt);
                    modGpuRtBytes.TryGetValue(camOwnerGuid, out long prevBytes);
                    modGpuRtBytes[camOwnerGuid] = prevBytes + rtBytes;
                }
            }

            double jitterX = 0.0, jitterY = 0.0;
            bool hasSubpixelJitter = false;
            try
            {
                var proj = cam.projectionMatrix;
                var nonJit = cam.nonJitteredProjectionMatrix;
                jitterX = Math.Round(proj.m02 - nonJit.m02, 6);
                jitterY = Math.Round(proj.m12 - nonJit.m12, 6);
                hasSubpixelJitter = Math.Abs(jitterX) > 1e-6 || Math.Abs(jitterY) > 1e-6;
            }
            catch { }

            camList.Add(new
            {
                name = cam.name,
                path = CoreDomain.GetTransformPath(cam.transform),
                enabled = cam.enabled,
                owner_mod_guid = camOwnerGuid,
                owner_assembly = camOwnerAsm,
                depth = cam.depth,
                pixel_width = cam.pixelWidth,
                pixel_height = cam.pixelHeight,
                rendering_path = cam.renderingPath.ToString(),
                actual_rendering_path = cam.actualRenderingPath.ToString(),
                allow_hdr = cam.allowHDR,
                allow_msaa = cam.allowMSAA,
                depth_texture_mode = cam.depthTextureMode.ToString(),
                temporal_state = new
                {
                    depth_texture_mode = cam.depthTextureMode.ToString(),
                    has_subpixel_jitter = hasSubpixelJitter,
                    jitter_x = jitterX,
                    jitter_y = jitterY
                },
                near_clip = cam.nearClipPlane,
                far_clip = cam.farClipPlane,
                fov = Math.Round(cam.fieldOfView, 2),
                clear_flags = cam.clearFlags.ToString(),
                culling_mask = cam.cullingMask,
                use_occlusion_culling = cam.useOcclusionCulling,
                layer_cull_spherical = cam.layerCullSpherical,
                layer_cull_distances = nonZeroCulls,
                target_texture = rt != null ? $"{rt.name} ({rt.width}x{rt.height})" : null,
                command_buffer_count = cam.commandBufferCount,
                command_buffers = cmdBuffers,
                render_hook_scripts = scripts
            });
        }

        // 2. EFT 1.3.5.1 RenderStack architecture snapshot (features, camera renderers, image effects, upscaler, AA, volumes)
        var sceneAnomalies = new List<string>();
        object renderStackSnapshot = BuildRenderStackSnapshot(allowSceneScan: !fastMode, sceneAnomalies);

        // 3. ReflectionProbes (skip full-scene scan in fast F10 replay mode)
        object[] probes = fastMode
            ? Array.Empty<object>()
            : UnityEngine.Object.FindObjectsByType<ReflectionProbe>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(p => p != null && p.enabled)
                .Select(p => new
                {
                    name = p.name,
                    mode = p.mode.ToString(),
                    refresh_mode = p.refreshMode.ToString(),
                    time_slicing_mode = p.timeSlicingMode.ToString(),
                    resolution = p.resolution,
                    importance = p.importance,
                    intensity = Math.Round(p.intensity, 3),
                    hdr = p.hdr,
                    culling_mask = p.cullingMask,
                    size = new { x = Math.Round(p.size.x, 1), y = Math.Round(p.size.y, 1), z = Math.Round(p.size.z, 1) },
                    distance_m = Math.Round(Vector3.Distance(refPos, p.transform.position), 2)
                })
                .OrderBy(p => p.distance_m)
                .Cast<object>()
                .ToArray();

        // 4. RenderTextures (reuse shared bundle scan when running under F10)
        var rts = ReplaySnapshotBundler.SharedRenderTexturesForBundle ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
        long totalRtBytes = 0;
        int createdRtCount = 0;
        var rtRows = new List<(long Bytes, object Info)>(rts.Length);
        var rtTuples = new List<(string Name, int Width, int Height, bool Created, long Bytes)>(rts.Length);
        for (int i = 0; i < rts.Length; i++)
        {
            var rt = rts[i];
            if (rt == null) continue;
            bool created = rt.IsCreated();
            if (created) createdRtCount++;
            long bytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt);
            totalRtBytes += bytes;
            string rtName = string.IsNullOrEmpty(rt.name) ? "(unnamed)" : rt.name;
            string gf = rt.graphicsFormat.ToString();
            if (created)
            {
                rtTuples.Add((rtName, rt.width, rt.height, true, bytes));
            }
            rtRows.Add((bytes, new
            {
                name = rtName,
                width = rt.width,
                height = rt.height,
                volume_depth = rt.volumeDepth,
                format = rt.format.ToString(),
                graphics_format = gf,
                srgb = rt.sRGB,
                filter_mode = rt.filterMode.ToString(),
                wrap_mode = rt.wrapMode.ToString(),
                depth_bits = rt.depth,
                anti_aliasing = rt.antiAliasing,
                mip_map = rt.useMipMap,
                uav = rt.enableRandomWrite,
                dimension = rt.dimension.ToString(),
                created,
                memory_mb = Math.Round(bytes / (1024.0 * 1024.0), 3)
            }));
        }
        rtRows.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        var dupRtGroups = OdtTelemetry.Shared.Analysis.DiagHeuristics.DetectDuplicateRenderTextures(rtTuples);
        for (int i = 0; i < dupRtGroups.Count; i++)
        {
            var g = dupRtGroups[i];
            sceneAnomalies.Add($"DUPLICATE_RENDER_TEXTURES:{g.Name}x{g.Count}({g.TotalMb:F1}MB)");
        }

        // 5. O(1) Culling & camera-anchor summary
        object cullingSummary = BuildCullingSummaryO1(fastMode);

        return new
        {
            fast_mode = fastMode,
            anomaly_count = sceneAnomalies.Count,
            anomalies = sceneAnomalies,
            cameras = camList,
            render_stack = renderStackSnapshot,
            culling = cullingSummary,
            reflection_probes = probes,
            reflection_probes_skipped_in_fast_mode = fastMode,
            render_textures = new
            {
                total_count = rts.Length,
                created_count = createdRtCount,
                total_mb = Math.Round(totalRtBytes / (1024.0 * 1024.0), 2),
                duplicate_groups = dupRtGroups.Select(g => new
                {
                    name = g.Name,
                    width = g.Width,
                    height = g.Height,
                    count = g.Count,
                    total_mb = g.TotalMb
                }).ToArray(),
                top_20_largest = rtRows.Take(20).Select(x => x.Info).ToArray()
            },
            mod_gpu_footprint = modGpuNames.Keys
                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    mod_guid = g,
                    mod_name = modGpuNames[g],
                    active_cameras = modGpuCams.TryGetValue(g, out int cc) ? cc : 0,
                    target_rt_mb = modGpuRtBytes.TryGetValue(g, out long rb) ? Math.Round(rb / (1024.0 * 1024.0), 2) : 0.0,
                    render_hooks = modGpuHooks.TryGetValue(g, out var hl) ? hl.Take(12).ToArray() : Array.Empty<string>()
                })
                .ToArray()
        };
    }

    private static object BuildRenderStackSnapshot(bool allowSceneScan, List<string> sceneAnomalies)
    {
        var stacks = CollectActiveRenderStacks(allowSceneScan);
        string camMgrType = null;
        bool? usesDlss = null;
        bool? camMgrSsrEnabled = null;
        bool? rsSsrEnabled = null;
        string rsSsrQuality = null;
        string settingsSsrMode = null;
        bool? settingsSsrEnabled = null;
        try
        {
            if (CameraManager.Exist && CameraManager.Instance != null)
            {
                camMgrType = GetIl2CppRuntimeClassName(CameraManager.Instance as Il2CppObjectBase);
                usesDlss = CameraManager.Instance.UsesDLSSUpscaler();
                camMgrSsrEnabled = CameraManager.Instance.GetSSREnabled();
            }
        }
        catch { }

        try
        {
            var rsSsr = stacks.Count > 0 ? FindFeature<ScreenSpaceReflections>(stacks[0]) : null;
            if (rsSsr != null)
            {
                rsSsrEnabled = rsSsr.IsEnabled;
                rsSsrQuality = rsSsr.Quality.ToString();
            }
        }
        catch { }

        try
        {
            if (Singleton<SettingsManager>.Instantiated && Singleton<SettingsManager>.Instance?.Graphics?.Settings?.SSR != null)
            {
                var ssrVal = Singleton<SettingsManager>.Instance.Graphics.Settings.SSR.Value;
                settingsSsrMode = ssrVal.ToString();
                settingsSsrEnabled = ssrVal != ESSRMode.Off;
            }
        }
        catch { }

        bool? ssrEnabled = rsSsrEnabled ?? settingsSsrEnabled ?? camMgrSsrEnabled;

        var stackRows = new List<object>(stacks.Count);
        for (int sIdx = 0; sIdx < stacks.Count; sIdx++)
        {
            var stack = stacks[sIdx];
            string profileName = null;
            try { profileName = stack.Profile != null ? stack.Profile.name : null; } catch { }

            var features = new List<string>();
            try
            {
                var featList = stack._features?._features;
                if (featList != null)
                {
                    for (int i = 0; i < featList.Count; i++)
                    {
                        var f = featList[i];
                        if (f != null) features.Add(GetIl2CppRuntimeClassName(f as Il2CppObjectBase) ?? f.GetType().Name);
                    }
                }
            }
            catch { }

            var rendererRows = new List<object>();
            try
            {
                var crList = stack._renderers;
                if (crList != null)
                {
                    for (int i = 0; i < crList.Count; i++)
                    {
                        var cr = crList[i];
                        if (cr == null) continue;

                        var featRenderers = new List<object>();
                        var frList = cr._renderers;
                        if (frList != null)
                        {
                            for (int j = 0; j < frList.Count; j++)
                            {
                                var fr = frList[j];
                                if (fr == null) continue;
                                featRenderers.Add(new
                                {
                                    type = GetIl2CppRuntimeClassName(fr as Il2CppObjectBase) ?? fr.GetType().Name,
                                    depth_texture_mode = fr.DepthTextureMode.ToString()
                                });
                            }
                        }

                        var imgEffects = new List<object>();
                        var ieList = cr._imageEffects?._imageEffects;
                        if (ieList != null)
                        {
                            for (int j = 0; j < ieList.Count; j++)
                            {
                                var ie = ieList[j];
                                if (ie == null) continue;
                                imgEffects.Add(new
                                {
                                    type = GetIl2CppRuntimeClassName(ie as Il2CppObjectBase) ?? ie.GetType().Name,
                                    enabled = ie.IsEnabled
                                });
                            }
                        }

                        var aaObj = cr._antialiasing;
                        var upObj = cr._upscaler;
                        bool? upEmpty = null;
                        try { if (upObj != null) upEmpty = upObj.IsEmpty(); } catch { }

                        rendererRows.Add(new
                        {
                            camera_name = cr.Camera != null ? cr.Camera.name : null,
                            camera_type = cr.CameraType.ToString(),
                            output_width = cr._outputSize.x,
                            output_height = cr._outputSize.y,
                            antialiasing = aaObj != null ? (GetIl2CppRuntimeClassName(aaObj as Il2CppObjectBase) ?? aaObj.GetType().Name) : null,
                            upscaler = upObj != null ? (GetIl2CppRuntimeClassName(upObj as Il2CppObjectBase) ?? upObj.GetType().Name) : null,
                            upscaler_empty = upEmpty,
                            feature_renderer_count = featRenderers.Count,
                            feature_renderers = featRenderers,
                            image_effect_count = imgEffects.Count,
                            image_effects = imgEffects
                        });
                    }
                }
            }
            catch { }

            object volumeSummary = null;
            try
            {
                var vs = stack.VolumeSystem;
                if (vs != null)
                {
                    int volCount = vs._volumes != null ? vs._volumes.Count : 0;
                    int playerVolCount = vs._playerVolumes != null ? vs._playerVolumes.Count : 0;
                    int errCount = vs._errors != null ? vs._errors.Count : 0;
                    if (errCount > 0)
                    {
                        sceneAnomalies.Add($"RENDERSTACK_VOLUME_ERRORS:{errCount}");
                    }
                    var volRows = new List<object>();
                    if (vs._volumes != null)
                    {
                        int cap = Math.Min(vs._volumes.Count, 30);
                        for (int i = 0; i < cap; i++)
                        {
                            var v = vs._volumes[i];
                            if (v == null) continue;
                            volRows.Add(new
                            {
                                name = v.gameObject != null ? v.gameObject.name : v.name,
                                enabled = v.enabled,
                                is_global = v.IsGlobal,
                                priority = v.Priority,
                                properties_count = v._properties != null ? v._properties.Count : 0,
                                zones_count = v._zones != null ? v._zones.Count : 0
                            });
                        }
                    }
                    volumeSummary = new
                    {
                        global_volume = vs.GlobalVolume != null ? vs.GlobalVolume.name : null,
                        volumes_count = volCount,
                        player_volumes_count = playerVolCount,
                        errors_count = errCount,
                        volumes = volRows
                    };
                }
            }
            catch { }

            stackRows.Add(new
            {
                profile = profileName,
                feature_count = features.Count,
                features,
                camera_renderers = rendererRows,
                volume_system = volumeSummary
            });
        }

        return new
        {
            active = stacks.Count > 0,
            camera_manager_type = camMgrType,
            uses_dlss_upscaler = usesDlss,
            ssr_enabled = ssrEnabled,
            ssr_quality = rsSsrQuality ?? settingsSsrMode,
            camera_manager_ssr_enabled = camMgrSsrEnabled,
            stack_count = stacks.Count,
            stacks = stackRows
        };
    }

    private static object BuildCullingSummaryO1(bool fastMode)
    {
        Camera mainCam = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance.Camera : Camera.main;
        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);
        bool isHeadless = RaidControlDomain.IsHeadlessRuntime();
        Player mainPlayer = gw != null ? gw.MainPlayer : null;

        double? camToPlayerDistM = null;
        try
        {
            if (mainCam != null && mainPlayer != null && mainPlayer.PlayerBones != null && mainPlayer.Transform != null)
            {
                camToPlayerDistM = Math.Round(Vector3.Distance(mainCam.transform.position, mainPlayer.Position), 2);
            }
        }
        catch { }

        var activeTerrains = new List<object>();
        try
        {
            var terrains = Terrain.activeTerrains;
            if (terrains != null)
            {
                for (int i = 0; i < terrains.Length; i++)
                {
                    Terrain t = terrains[i];
                    if (t == null) continue;
                    activeTerrains.Add(new
                    {
                        name = t.name,
                        enabled = t.enabled,
                        draw_heightmap = t.drawHeightmap,
                        draw_trees_and_foliage = t.drawTreesAndFoliage
                    });
                }
            }
        }
        catch { }

        int dcoTotal = 0, dcoEnabled = 0, dcoHasEntered = 0, dcoLocked = 0;
        try
        {
            if (!fastMode)
            {
                var dcos = UnityEngine.Object.FindObjectsByType<DisablerCullingObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                dcoTotal = dcos.Length;
                for (int i = 0; i < dcos.Length; i++)
                {
                    var dco = dcos[i];
                    if (dco == null) continue;
                    if (dco.enabled) dcoEnabled++;
                    if (dco.HasEntered) dcoHasEntered++;
                    if (dco._lockState) dcoLocked++;
                }
            }
        }
        catch { }

        bool pcExists = false;
        bool pcAdaptiveGridReady = false;
        bool pcJobInFlight = false;
        int? pcCellId = null;
        bool? pcActiveCellNull = null;
        int pcOverlapCells = 0;
        int? pcSnapAllowed = null;
        double? pcLodBias = null;
        int screenSwitchersTotal = 0;
        int screenSwitchersShowingProxy = 0;
        try
        {
            pcExists = PerfectCullingCrossSceneSampler.Exists;
            var sampler = pcExists ? PerfectCullingCrossSceneSampler.Instance : null;
            var adaptiveGrid = PerfectCullingAdaptiveGrid.Instance;
            pcAdaptiveGridReady = adaptiveGrid != null && adaptiveGrid.RuntimeBVH != null;
            // Passive snapshot: check IsCompleted only, never call .Complete().
            pcJobInFlight = sampler != null && !sampler._recomputeVisibilityJobHandle.IsCompleted;

            if (inRaid && !isHeadless && pcExists && pcAdaptiveGridReady)
            {
                var cellLock = PerfectCullingCrossSceneSampler.kSetCullingCellLock;
                bool lockTaken = false;
                try
                {
                    if (cellLock != null)
                        Il2CppSystem.Threading.Monitor.TryEnter(cellLock, 0, ref lockTaken);
                    if (cellLock == null || lockTaken)
                    {
                        pcCellId = PerfectCullingCrossSceneSampler._cullingCellId;
                        pcActiveCellNull = PerfectCullingCrossSceneSampler._activeCell == null;
                        if (!pcJobInFlight)
                        {
                            int rawOverlap = PerfectCullingCrossSceneSampler._numOverlapCells;
                            pcOverlapCells = rawOverlap > 0 ? rawOverlap : 0;
                            int allowed = 0;
                            var snapArr = PerfectCullingCrossSceneSampler.kTempOverlapSnapAllowed;
                            if (snapArr != null && pcOverlapCells > 0)
                            {
                                int n = Math.Min(pcOverlapCells, snapArr.Length);
                                for (int i = 0; i < n; i++)
                                {
                                    if (snapArr[i]) allowed++;
                                }
                            }
                            pcSnapAllowed = allowed;
                        }
                        pcLodBias = Math.Round(PerfectCullingCrossSceneSampler._lodBias, 4);
                    }
                }
                finally
                {
                    if (lockTaken && cellLock != null)
                        Il2CppSystem.Threading.Monitor.Exit(cellLock);
                }
            }

            var allSwitchers = ScreenDistanceSwitcher.AllSwitchers;
            if (allSwitchers != null)
            {
                for (int i = 0; i < allSwitchers.Count; i++)
                {
                    var sw = allSwitchers[i];
                    if (sw == null) continue;
                    screenSwitchersTotal++;
                    if (sw.IsVisible) screenSwitchersShowingProxy++;
                }
            }
        }
        catch { }

        bool hizPresent = false;
        int hizRendererCount = 0;
        try
        {
            var hiz = FindFeature<HiZGpuCulling>(TryGetPrimaryRenderStack(allowSceneScan: false));
            if (hiz != null)
            {
                hizPresent = true;
                hizRendererCount = hiz._renderers != null ? hiz._renderers.Count : 0;
            }
        }
        catch { }

        return new
        {
            main_cam_name = mainCam != null ? mainCam.name : null,
            main_cam_use_occlusion_culling = mainCam != null ? (bool?)mainCam.useOcclusionCulling : null,
            cam_to_player_dist_m = camToPlayerDistM,
            active_terrains = activeTerrains,
            disabler_culling_objects = new
            {
                total = dcoTotal,
                enabled_count = dcoEnabled,
                has_entered_count = dcoHasEntered,
                locked_count = dcoLocked
            },
            perfect_culling_exists = pcExists,
            perfect_culling_adaptive_grid_ready = pcAdaptiveGridReady,
            perfect_culling_job_in_flight = pcJobInFlight,
            perfect_culling_cell_id = pcCellId,
            perfect_culling_active_cell_null = pcActiveCellNull,
            perfect_culling_overlap_cells = pcOverlapCells,
            perfect_culling_snap_allowed = pcSnapAllowed,
            perfect_culling_lod_bias = pcLodBias,
            screen_switchers_total = screenSwitchersTotal,
            screen_switchers_showing_proxy = screenSwitchersShowingProxy,
            hiz_gpu_culling_present = hizPresent,
            hiz_gpu_culling_renderers = hizRendererCount
        };
    }

    // -------------------------------------------------------------------------
    // Actions: weather/set, weather/lock
    // -------------------------------------------------------------------------

    private object ActionWeatherSet(JsonObject body)
    {
        var wc = RequireWeatherController();
        EnsureWeatherDebugActive(wc);
        var wd = wc.WeatherDebug;
        bool isEmptyDebug = wd.TryCast<EmptyWeatherDebugController>() != null;

        float? cloudDensity = body.GetFloat("cloud_density");
        float? fog = body.GetFloat("fog");
        float? rain = body.GetFloat("rain");
        float? windMag = body.GetFloat("wind_magnitude");
        float? hour = body.GetFloat("hour");

        if (cloudDensity.HasValue)
        {
            wd.CloudDensity = cloudDensity.Value;
            ForceSunRecalculateNextFrame();
        }
        if (fog.HasValue) wd.Fog = fog.Value;
        if (rain.HasValue) wd.Rain = rain.Value;
        if (windMag.HasValue) wd.WindMagnitude = windMag.Value;

        bool changedWeatherCurve = cloudDensity.HasValue || fog.HasValue || rain.HasValue || windMag.HasValue;
        if (changedWeatherCurve)
        {
            try { wc.UpdateComponents(); } catch { }
        }

        if (hour.HasValue)
        {
            ApplyHourChange(wc, hour.Value);
            if (_weatherLocked)
            {
                _hourModifiedWhileLocked = true;
            }
        }

        string wcType = GetIl2CppRuntimeClassName(wc as Il2CppObjectBase) ?? wc.GetType().Name;
        EventBus.Emit("weather_set", "renderstack", new
        {
            controller = wcType,
            cloud_density = wd.CloudDensity,
            fog = wd.Fog,
            rain = wd.Rain,
            wind_magnitude = wd.WindMagnitude,
            hour = wd.GetHour()
        });

        return new
        {
            controller = wcType,
            weather_debug_is_empty = isEmptyDebug,
            debug_enabled = wd.Enabled,
            cloud_density = wd.CloudDensity,
            fog = wd.Fog,
            rain = wd.Rain,
            wind_magnitude = wd.WindMagnitude,
            hour = wd.GetHour(),
            note = isEmptyDebug ? "WeatherControllerRs uses EmptyWeatherDebugController; hour changes also route through UpdateDateTime()." : null
        };
    }

    private object ActionWeatherLock(JsonObject body)
    {
        bool locked = body.GetBool("locked") ?? true;
        if (locked)
        {
            var wc = RequireWeatherController();
            bool wasLocked = _weatherLocked;
            if (!_weatherLocked)
            {
                _savedWeatherLock = SnapshotWeatherState(wc);
                _hourModifiedWhileLocked = false;
                EnsureWeatherDebugActive(wc);
                if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance?.CurrentTime != null)
                {
                    TODSkyProvider.Instance.CurrentTime.LockCurrentTime = true;
                }
                _weatherLocked = true;
                EventBus.Emit("weather_lock", "renderstack", new
                {
                    locked = true,
                    cloud_density = wc.WeatherDebug.CloudDensity,
                    fog = wc.WeatherDebug.Fog,
                    rain = wc.WeatherDebug.Rain,
                    wind_magnitude = wc.WeatherDebug.WindMagnitude
                });
            }
            bool timeLocked = TODSkyProvider.IsAvailable &&
                TODSkyProvider.Instance?.CurrentTime != null &&
                TODSkyProvider.Instance.CurrentTime.LockCurrentTime;
            return new
            {
                locked = true,
                was_locked = wasLocked,
                time_locked = timeLocked,
                cloud_density = wc.WeatherDebug.CloudDensity,
                fog = wc.WeatherDebug.Fog,
                rain = wc.WeatherDebug.Rain,
                wind_magnitude = wc.WeatherDebug.WindMagnitude,
                hour = wc.WeatherDebug.GetHour()
            };
        }
        else
        {
            bool wasLocked = _weatherLocked;
            if (_weatherLocked)
            {
                UnlockWeatherInternal();
                EventBus.Emit("weather_lock", "renderstack", new { locked = false });
            }
            return new
            {
                locked = false,
                was_locked = wasLocked
            };
        }
    }

    private void UnlockWeatherInternal()
    {
        var saved = _savedWeatherLock;
        bool restoreHour = _hourModifiedWhileLocked;
        _weatherLocked = false;
        _savedWeatherLock = null;
        _hourModifiedWhileLocked = false;
        if (saved != null)
        {
            RestoreWeatherState(saved, restoreHour: restoreHour, restoreLockCurrentTime: true);
        }
    }

    // -------------------------------------------------------------------------
    // Probe Preset: shadow_hooks (EFT 1.3.5.1 RenderStack + legacy targets)
    // -------------------------------------------------------------------------

    private static ProbeSpec CreateShadowHooksProbe()
    {
        return new ProbeSpec
        {
            Name = "shadow_hooks",
            DurationSec = 5.0f,
            CaptureCallers = false,
            Targets = new List<ProbeTargetSpec>
            {
                new() { Assembly = "RenderStack", Type = "RenderStackStructure.Core.RenderStack", Method = "EarlyUpdate", Label = "RenderStack.EarlyUpdate" },
                new() { Assembly = "RenderStack", Type = "RenderStackStructure.Core.RenderStack", Method = "LateUpdate", Label = "RenderStack.LateUpdate" },
                new() { Assembly = "RenderStack", Type = "RenderStackStructure.Core.CameraRenderer", Method = "Render", Label = "CameraRenderer.Render" },
                new() { Assembly = "RenderStack", Type = "RenderStackStructure.DistantShadowsStructure.DistantShadows", Method = "LateUpdate", Label = "DistantShadows.LateUpdate" },
                new() { Assembly = "RenderStack", Type = "RenderStackStructure.PbrSkyStructure.PbrSky", Method = "LateUpdate", Label = "PbrSky.LateUpdate" },
                new() { Assembly = "Assembly-CSharp", Type = "EFT.Weather.WeatherControllerRs", Method = "LateUpdate", Label = "WeatherControllerRs.LateUpdate" },
                new() { Assembly = "Assembly-CSharp", Type = "DistantShadow", Method = "Update", Label = "LegacyDistantShadow.Update" },
                new() { Assembly = "Assembly-CSharp", Type = "TOD_Sky", Method = "LateUpdate", Label = "TOD_Sky.LateUpdate" }
            }
        };
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool IsTruthy(Dictionary<string, string> query, string key)
    {
        return query != null && query.TryGetValue(key, out string val) &&
            (val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase));
    }

    private static ITODSky GetTodSky()
    {
        try
        {
            if (MonoBehaviourSingleton<TOD_Sky>.Instantiated && MonoBehaviourSingleton<TOD_Sky>.Instance != null)
            {
                return MonoBehaviourSingleton<TOD_Sky>.Instance.TryCast<ITODSky>();
            }
        }
        catch { }

        try
        {
            if (TODSkyProvider.IsAvailable) return TODSkyProvider.Instance;
        }
        catch { }

        return null;
    }

    private static Light GetTodSkyLight(ITODSky todSky)
    {
        if (todSky == null) return null;
        try
        {
            var fullSky = todSky.TryCast<TOD_Sky>();
            if (fullSky != null && fullSky.Components != null && fullSky.Components.LightSource != null)
            {
                return fullSky.Components.LightSource;
            }
            return todSky.LightObject;
        }
        catch
        {
            return null;
        }
    }

    private static Light GetSunLight()
    {
        var pbrSky = FindFeature<PbrSky>(TryGetPrimaryRenderStack(allowSceneScan: false));
        if (pbrSky != null)
        {
            try
            {
                if (pbrSky.Sun != null) return pbrSky.Sun;
            }
            catch { }
        }
        return GetTodSkyLight(GetTodSky());
    }

    private static Light RequireSunLight()
    {
        return GetSunLight() ?? throw new InvalidOperationException("Sun light is not available (neither RenderStack PbrSky nor TOD_Sky active).");
    }

    private static IWeatherController RequireWeatherController()
    {
        var wc = WeatherController.Instance;
        if (wc == null || wc.WeatherDebug == null)
        {
            throw new InvalidOperationException("EFT.Weather.WeatherController.Instance is not available.");
        }
        return wc;
    }

    private static DistantShadow FindLegacyDistantShadow(bool allowSceneFallback = true)
    {
        if (CameraManager.Exist && CameraManager.Instance != null && CameraManager.Instance.Camera != null)
        {
            var ds = CameraManager.Instance.Camera.GetComponentInChildren<DistantShadow>(true);
            if (ds != null) return ds;
        }
        return allowSceneFallback
            ? UnityEngine.Object.FindFirstObjectByType<DistantShadow>(FindObjectsInactive.Include)
            : null;
    }

    private static object BuildSunState(PbrSky pbrSky, ITODSky todSky, Light sunLight)
    {
        object lightObj = sunLight != null ? new
        {
            name = sunLight.name,
            enabled = sunLight.enabled,
            active = sunLight.gameObject.activeInHierarchy,
            type = sunLight.type.ToString(),
            shadows = sunLight.shadows.ToString(),
            shadow_resolution = sunLight.shadowResolution.ToString(),
            shadow_strength = Math.Round(sunLight.shadowStrength, 4),
            shadow_bias = sunLight.shadowBias,
            shadow_normal_bias = sunLight.shadowNormalBias,
            shadow_near_plane = sunLight.shadowNearPlane,
            intensity = Math.Round(sunLight.intensity, 4),
            culling_mask = sunLight.cullingMask,
            culling_mask_layers = DecodeLayerMask(sunLight.cullingMask),
            command_buffer_count = sunLight.commandBufferCount,
            command_buffers = InspectLightCommandBuffers(sunLight)
        } : null;

        if (pbrSky != null)
        {
            // Fika.Headless (Null Device) leaves Sky_Rs backing references uninitialized so IsDay/SunDirection
            // can throw Il2CppException(NullReferenceException); guard each read so /snapshot/shadows stays healthy.
            float? hour = null;
            bool? isDay = null;
            double? sunAltDeg = null;
            double? moonAltDeg = null;
            object sunDirObj = null;
            double? sunVisibility = null;
            double? clearSky = null;
            double? cloudiness = null;
            double? fogginess = null;
            try { if (TODSkyProvider.IsAvailable) hour = TODSkyProvider.Hour; } catch { }
            try { isDay = pbrSky.IsDay; } catch { }
            try
            {
                var sd = pbrSky.SunDirection;
                sunAltDeg = Math.Round(Mathf.Asin(Mathf.Clamp(sd.y, -1f, 1f)) * Mathf.Rad2Deg, 2);
                sunDirObj = new { x = Math.Round(sd.x, 4), y = Math.Round(sd.y, 4), z = Math.Round(sd.z, 4) };
            }
            catch { }
            try
            {
                var md = pbrSky.MoonDirection;
                moonAltDeg = Math.Round(Mathf.Asin(Mathf.Clamp(md.y, -1f, 1f)) * Mathf.Rad2Deg, 2);
            }
            catch { }
            try { sunVisibility = Math.Round(pbrSky.SunVisibility, 4); } catch { }
            try { clearSky = Math.Round(pbrSky.ClearSky, 4); } catch { }
            try { cloudiness = Math.Round(pbrSky.Cloudiness, 4); } catch { }
            try { fogginess = Math.Round(pbrSky.Fogginess, 4); } catch { }

            return new
            {
                backend = "RenderStack.PbrSky",
                is_day = isDay,
                is_night = isDay.HasValue ? (bool?)!isDay.Value : null,
                hour,
                sun_alt_deg = sunAltDeg,
                moon_alt_deg = moonAltDeg,
                sun_direction = sunDirObj,
                sun_visibility = sunVisibility,
                clear_sky = clearSky,
                cloudiness,
                fogginess,
                light = lightObj
            };
        }

        if (todSky != null)
        {
            var fullSky = todSky.TryCast<TOD_Sky>();
            bool? isDay = null;
            float? hour = null;
            double? sunAltDeg = null;
            double? moonAltDeg = null;
            object sunDirObj = null;
            double? sunVisibility = null;
            double? clearSky = null;
            float? updateInterval = null;
            try { isDay = todSky.IsDay; } catch { }
            try { hour = todSky.Cycle != null ? (float?)todSky.Cycle.Hour : null; } catch { }
            try
            {
                var sd = todSky.SunDirection;
                sunAltDeg = Math.Round(Mathf.Asin(Mathf.Clamp(sd.y, -1f, 1f)) * Mathf.Rad2Deg, 2);
                sunDirObj = new { x = Math.Round(sd.x, 4), y = Math.Round(sd.y, 4), z = Math.Round(sd.z, 4) };
            }
            catch { }
            try
            {
                if (fullSky != null)
                    moonAltDeg = Math.Round(Mathf.Asin(Mathf.Clamp(fullSky.MoonDirection.y, -1f, 1f)) * Mathf.Rad2Deg, 2);
            }
            catch { }
            try { sunVisibility = Math.Round(todSky.SunVisibility, 4); } catch { }
            try { clearSky = Math.Round(todSky.ClearSky, 4); } catch { }
            try { updateInterval = todSky.UpdateInterval; } catch { }

            return new
            {
                backend = fullSky != null ? "TOD_Sky" : "ITODSky",
                is_day = isDay,
                is_night = isDay.HasValue ? (bool?)!isDay.Value : null,
                hour,
                sun_alt_deg = sunAltDeg,
                moon_alt_deg = moonAltDeg,
                sun_direction = sunDirObj,
                sun_visibility = sunVisibility,
                clear_sky = clearSky,
                update_interval = updateInterval,
                light = lightObj
            };
        }

        return lightObj != null ? new { backend = "LightOnly", light = lightObj } : null;
    }

    private static object BuildDistantShadowState(DistantShadows rsDs, DistantShadow legacyDs)
    {
        if (rsDs != null)
        {
            return new
            {
                present = true,
                backend = "RenderStack.DistantShadows",
                enabled = rsDs.IsEnabled,
                active = rsDs.IsActive,
                status = rsDs.Status.ToString(),
                casters_count = rsDs._casters != null ? rsDs._casters.Length : 0,
                renderers_count = rsDs._renderers != null ? rsDs._renderers.Count : 0,
                sources_count = rsDs._sources != null ? rsDs._sources.Count : 0,
                scanned = rsDs._scanned,
                is_update_due = rsDs._isUpdateDue,
                legacy_present = legacyDs != null
            };
        }

        if (legacyDs != null)
        {
            return new
            {
                present = true,
                backend = "Legacy.DistantShadow",
                enabled = legacyDs.enabled,
                active = legacyDs.gameObject.activeInHierarchy,
                game_object = legacyDs.gameObject.name,
                shadow_pixels_size = legacyDs.ShadowPixelsSize,
                global_shadow_half_size = legacyDs.GlobalShadowHalfSize,
                objects_per_frame = legacyDs.ObjectsPerFrame,
                objects_to_render_info = DistantShadow.ObjectsToRenderInfo,
                objects_to_render_per_frame_info = DistantShadow.ObjectsToRenderPerFrameInfo,
                last_time_to_update_s = Math.Round(DistantShadow.LastTimeToUpdateInfo, 3),
                current_mask_resolution = legacyDs.CurrentMaskResolution.ToString(),
                render_list_count = legacyDs._renderList != null ? legacyDs._renderList.Count : 0
            };
        }

        return new { present = false };
    }

    private static void SetLegacyDistantShadowEnabledSafe(DistantShadow ds, bool enable)
    {
        if (ds == null) return;
        if (!enable)
        {
            ds.enabled = false;
            ds._renderObjectsCmdBuf?.Clear();
            ds._computeMaskCmdBuf?.Clear();
            ds._computeMaskOpticCmdBuf?.Clear();
            ds._afterShadowCmdBuf?.Clear();
            if (ds._enableKeywordsCmdBuf != null)
            {
                ds._enableKeywordsCmdBuf.Clear();
                ds.DisableKeywords(ds._enableKeywordsCmdBuf);
                ds._enableKeywordsCmdBuf.DisableShaderKeyword(UseGaussDistributionKeyword);
            }
            if (ds._enableOpticKeywordsCmdBuf != null)
            {
                ds._enableOpticKeywordsCmdBuf.Clear();
                ds.DisableKeywords(ds._enableOpticKeywordsCmdBuf);
                ds._enableOpticKeywordsCmdBuf.DisableShaderKeyword(UseGaussDistributionKeyword);
            }
        }
        else
        {
            ds.enabled = true;
            if (ds.gameObject.activeInHierarchy && ds.EnableDistantShadowKeyword)
            {
                if (ds._enableKeywordsCmdBuf != null)
                {
                    ds._enableKeywordsCmdBuf.Clear();
                    ds.SetupKeywords(ds._enableKeywordsCmdBuf, opticCamera: false);
                }
                if (ds._enableOpticKeywordsCmdBuf != null)
                {
                    ds._enableOpticKeywordsCmdBuf.Clear();
                    ds.SetupKeywords(ds._enableOpticKeywordsCmdBuf, opticCamera: true);
                }
            }
        }
    }

    private static void ApplyHourChange(IWeatherController wc, float hour)
    {
        float clamped = Mathf.Repeat(hour, 24f);
        try { wc.WeatherDebug?.SetHour(clamped); } catch { }

        DateTime baseDate = DateTime.Today;
        try
        {
            if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance?.Cycle != null)
            {
                baseDate = new DateTime(TODSkyProvider.Instance.Cycle.DateTime.Ticks).Date;
            }
        }
        catch { }

        DateTime managedTarget = baseDate.AddHours(clamped);
        var targetDt = new Il2CppSystem.DateTime(managedTarget.Ticks);
        try { wc.UpdateDateTime(targetDt); } catch { }

        try
        {
            if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
            {
                var curTime = TODSkyProvider.Instance.CurrentTime;
                var gdt = curTime?.GameDateTime;
                if (gdt != null && gdt.Locked)
                {
                    gdt.ResetForce(targetDt);
                }
                else if (TODSkyProvider.Instance.Cycle != null)
                {
                    TODSkyProvider.Instance.Cycle.Hour = clamped;
                }
            }
        }
        catch { }

        ForceSunRecalculateNextFrame();
    }

    private static void ForceSunRecalculateNextFrame()
    {
        try
        {
            if (MonoBehaviourSingleton<TOD_Sky>.Instantiated)
            {
                var sky = MonoBehaviourSingleton<TOD_Sky>.Instance;
                if (sky != null) sky.timeSinceLightUpdate = float.MaxValue;
            }
        }
        catch { }
    }

    private static SavedWeatherState SnapshotWeatherState(IWeatherController wc)
    {
        var wd = wc.WeatherDebug;
        var s = new SavedWeatherState
        {
            Controller = wc,
            ControllerUnityObj = wc.TryCast<UnityEngine.Object>(),
            WasDebugEnabled = wd.Enabled,
            CloudDensity = wd.CloudDensity,
            Fog = wd.Fog,
            Rain = wd.Rain,
            WindMagnitude = wd.WindMagnitude,
            DebugDateTime = wd.Date != null ? wd.Date.DateTime : default
        };

        if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
        {
            try
            {
                s.HasTodDateTime = true;
                s.PrevTodCycleDateTime = TODSkyProvider.Instance.Cycle.DateTime;
                var curTime = TODSkyProvider.Instance.CurrentTime;
                if (curTime != null)
                {
                    s.HasLockCurrentTime = true;
                    s.PrevLockCurrentTime = curTime.LockCurrentTime;
                    s.PrevTodGameDateTime = curTime.GameDateTime != null
                        ? curTime.GameDateTime.Calculate()
                        : s.PrevTodCycleDateTime;
                }
                else
                {
                    s.PrevTodGameDateTime = s.PrevTodCycleDateTime;
                }
            }
            catch
            {
                s.HasTodDateTime = false;
            }
        }
        return s;
    }

    private static void EnsureWeatherDebugActive(IWeatherController wc)
    {
        var wd = wc.WeatherDebug;
        if (wd.Enabled) return;

        var curCurve = wc.WeatherCurve;
        IntPtr wdPtr = (wd as Il2CppObjectBase)?.Pointer ?? IntPtr.Zero;
        IntPtr curvePtr = (curCurve as Il2CppObjectBase)?.Pointer ?? IntPtr.Zero;
        if (curCurve != null && (wdPtr == IntPtr.Zero || wdPtr != curvePtr))
        {
            wd.CopyParams(curCurve);
        }

        if (wd.Date != null && TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
        {
            try
            {
                var curTime = TODSkyProvider.Instance.CurrentTime;
                Il2CppSystem.DateTime nowDt = (curTime != null && curTime.GameDateTime != null)
                    ? curTime.GameDateTime.Calculate()
                    : TODSkyProvider.Instance.Cycle.DateTime;
                wd.Date.DateTime = nowDt;
            }
            catch { }
        }

        wd.Enabled = true;
    }

    private static void RestoreWeatherState(SavedWeatherState s, bool restoreHour, bool restoreLockCurrentTime = false)
    {
        if (s.IsDestroyed()) return;

        var wc = s.Controller ?? WeatherController.Instance;
        if (wc == null || wc.WeatherDebug == null) return;

        var wd = wc.WeatherDebug;
        wd.CloudDensity = s.CloudDensity;
        wd.Fog = s.Fog;
        wd.Rain = s.Rain;
        wd.WindMagnitude = s.WindMagnitude;
        if (wd.Date != null && s.DebugDateTime.Ticks != 0)
        {
            wd.Date.DateTime = s.DebugDateTime;
        }
        wd.Enabled = s.WasDebugEnabled;
        try { wc.UpdateComponents(); } catch { }

        if (restoreLockCurrentTime && s.HasLockCurrentTime && TODSkyProvider.IsAvailable && TODSkyProvider.Instance?.CurrentTime != null)
        {
            TODSkyProvider.Instance.CurrentTime.LockCurrentTime = s.PrevLockCurrentTime;
        }

        if (restoreHour)
        {
            if (s.WasDebugEnabled && s.DebugDateTime.Ticks != 0)
            {
                try { wc.UpdateDateTime(s.DebugDateTime); } catch { }
            }
            else if (s.HasTodDateTime && TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
            {
                try
                {
                    TODSkyProvider.Instance.Cycle.DateTime = s.PrevTodCycleDateTime;
                    wc.UpdateDateTime(s.PrevTodGameDateTime);
                    var curTime = TODSkyProvider.Instance.CurrentTime;
                    if (curTime != null && curTime.GameDateTime != null)
                    {
                        if (curTime.GameDateTime.Locked)
                            curTime.GameDateTime.ResetForce(s.PrevTodGameDateTime);
                        else
                            curTime.GameDateTime.Reset(s.PrevTodGameDateTime);
                    }
                }
                catch { }
            }
        }

        ForceSunRecalculateNextFrame();
    }

    private static Vector3 GetReferencePosition()
    {
        if (CameraManager.Exist && CameraManager.Instance != null && CameraManager.Instance.Camera != null)
            return CameraManager.Instance.Camera.transform.position;
        if (Camera.main != null) return Camera.main.transform.position;
        if (Singleton<GameWorld>.Instantiated)
        {
            var gw = Singleton<GameWorld>.Instance;
            if (gw != null && gw.MainPlayer != null) return gw.MainPlayer.Position;
        }
        return Vector3.zero;
    }

    private static string[] DecodeLayerMask(int mask)
    {
        var list = new List<string>();
        for (int i = 0; i < 32; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            string name = LayerMask.LayerToName(i);
            list.Add(string.IsNullOrEmpty(name) ? $"{i}" : $"{i}:{name}");
        }
        return list.ToArray();
    }

    private static object[] InspectLightCommandBuffers(Light light)
    {
        if (light == null || light.commandBufferCount == 0) return Array.Empty<object>();
        var list = new List<object>();
        for (int i = 0; i < AllLightEvents.Length; i++)
        {
            var evt = AllLightEvents[i];
            var cbs = light.GetCommandBuffers(evt);
            if (cbs == null || cbs.Length == 0) continue;
            for (int j = 0; j < cbs.Length; j++)
            {
                var cb = cbs[j];
                if (cb == null) continue;
                list.Add(new
                {
                    light_event = evt.ToString(),
                    name = cb.name,
                    size_bytes = cb.sizeInBytes
                });
            }
        }
        return list.ToArray();
    }

    private static string[] GetCameraScriptHooks(Type type)
    {
        if (CameraScriptHookCache.TryGetValue(type, out var cached)) return cached;

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var hooks = new List<string>(4);
        if (HasMethodInHierarchy(type, "OnPreCull", flags)) hooks.Add("OnPreCull");
        if (HasMethodInHierarchy(type, "OnPreRender", flags)) hooks.Add("OnPreRender");
        if (HasMethodInHierarchy(type, "OnPostRender", flags)) hooks.Add("OnPostRender");
        if (HasMethodInHierarchy(type, "OnRenderImage", flags)) hooks.Add("OnRenderImage");

        var arr = hooks.ToArray();
        CameraScriptHookCache[type] = arr;
        return arr;
    }

    private static bool HasMethodInHierarchy(Type type, string methodName, BindingFlags flags)
    {
        for (Type cur = type; cur != null && cur != typeof(MonoBehaviour) && cur != typeof(Behaviour); cur = cur.BaseType)
        {
            if (cur.GetMethod(methodName, flags | BindingFlags.DeclaredOnly) != null)
            {
                return true;
            }
        }
        return false;
    }
}
