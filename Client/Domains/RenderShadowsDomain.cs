using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.EnvironmentEffect;
using EFT.Weather;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace OdtTelemetry.Domains;

internal sealed class RenderShadowsDomain : ITelemetryDomain
{
    private const string SingleCascadeKeyword = "SHADOWS_SINGLE_CASCADE_EFT";
    private const string SplitSpheresDisabledKeyword = "SHADOWS_SPLIT_SPHERES_EFT_DISABLED";
    private const string UseGaussDistributionKeyword = "USE_GAUSS_DISTRIBUTION";
    private const float TwoCascadeSplitValue = 0.33f;
    private static readonly Vector3 DefaultFourCascadeSplit = new(0.05f, 0.14f, 0.33f);

    private static readonly UnityEngine.Rendering.CameraEvent[] AllCameraEvents =
        (UnityEngine.Rendering.CameraEvent[])Enum.GetValues(typeof(UnityEngine.Rendering.CameraEvent));
    private static readonly UnityEngine.Rendering.LightEvent[] AllLightEvents =
        (UnityEngine.Rendering.LightEvent[])Enum.GetValues(typeof(UnityEngine.Rendering.LightEvent));

    private static readonly Dictionary<Type, string[]> CameraScriptHookCache = new();
    private static readonly FieldInfo PostProcessManagerInstanceField =
        typeof(PostProcessManager).GetField("s_Instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly FieldInfo PostProcessManagerVolumesField =
        typeof(PostProcessManager).GetField("m_Volumes", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static FieldInfo _dcoComponentsField;
    private static bool _dcoComponentsFieldResolved;
    internal static RenderTexture[] SharedRenderTexturesForBundle;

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

    private static readonly HashSet<string> SupportedUnityQualityProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "shadowCascades",
        "shadowDistance",
        "shadowResolution",
        "shadows",
        "lodBias",
        "maximumLODLevel",
        "pixelLightCount",
        "vSyncCount"
    };

    // Weather lock state (restored on unlock or shutdown)
    private bool _weatherLocked;
    private bool _hourModifiedWhileLocked;
    private SavedWeatherState _savedWeatherLock;
    private bool _wasInRaid;

    // Optional SunLight.intensity override guard against TOD_Sky.LateUpdate per-frame overwrite
    private float? _sunIntensityOverride;
    private bool _preCullHooked;

    public string Name => "render_shadows";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterMutator(new UnityQualityMutator());
        registry.RegisterMutator(new EftRenderMutator(this));

        registry.RegisterSnapshot("shadows", SnapshotShadows);
        registry.RegisterSnapshot("scene", SnapshotScene);

        registry.RegisterAction("weather", "set", ActionWeatherSet);
        registry.RegisterAction("weather", "lock", ActionWeatherLock);

        registry.RegisterProbePreset("shadow_hooks", CreateShadowHooksProbe);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        GameWorld gwForState = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gwForState);
        if (_wasInRaid && !inRaid)
        {
            _weatherLocked = false;
            _savedWeatherLock = null;
            _hourModifiedWhileLocked = false;
            ClearSunIntensityOverride();
        }
        _wasInRaid = inRaid;

        if (_weatherLocked && _savedWeatherLock != null &&
            !ReferenceEquals(_savedWeatherLock.Controller, null) &&
            _savedWeatherLock.Controller == null)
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

        ITODSky todSky = MonoBehaviourSingleton<TOD_Sky>.Instantiated
            ? (ITODSky)MonoBehaviourSingleton<TOD_Sky>.Instance
            : (TODSkyProvider.IsAvailable ? TODSkyProvider.Instance : null);
        if (todSky != null)
        {
            float sinAlt = Mathf.Clamp(todSky.SunDirection.y, -1f, 1f);
            scalars.SunAltDeg = Mathf.Asin(sinAlt) * Mathf.Rad2Deg;
            Light light = todSky is TOD_Sky fullSky
                ? (fullSky.Components != null ? fullSky.Components.LightSource : null)
                : todSky.LightObject;
            if (light != null)
            {
                scalars.SunIntensity = light.intensity;
                scalars.SunShadowsMode = (int)light.shadows;
            }
        }

        scalars.Clouds = 0f;
        scalars.Fog = 0f;
        scalars.Rain = 0f;
        var wc = WeatherController.Instance;
        if (wc != null && wc.WeatherCurve != null)
        {
            scalars.Clouds = wc.WeatherCurve.Cloudiness;
            scalars.Fog = wc.WeatherCurve.Fog;
            scalars.Rain = wc.WeatherCurve.Rain;
        }

        scalars.ShadowCascades = QualitySettings.shadowCascades;
        scalars.ShadowDist = QualitySettings.shadowDistance;
        scalars.LodBias = QualitySettings.lodBias;

        scalars.Indoor = -1;
        var envMgr = EnvironmentManager.Instance;
        if (envMgr != null && Singleton<GameWorld>.Instantiated)
        {
            var gw = Singleton<GameWorld>.Instance;
            var player = gw != null ? gw.MainPlayer : null;
            if (player != null && player.Profile != null && !string.IsNullOrEmpty(player.ProfileId))
            {
                EnvironmentType env = envMgr.GetPlayerCurrentEnvironmentType(player.ProfileId);
                scalars.Indoor = env == EnvironmentType.Indoor ? 1 : 0;
            }
        }

        scalars.SmoothieLodSkipped = ReflectionBridge.GetSmoothieLodSkipped();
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
    // Sun intensity pre-cull guard (TOD_Sky.LateUpdate overwrites LightSource.intensity)
    // -------------------------------------------------------------------------

    private void SetSunIntensityOverride(float? value)
    {
        if (value.HasValue)
        {
            var sun = GetSunLight();
            if (sun == null)
            {
                ClearSunIntensityOverride();
                throw new InvalidOperationException("TOD_Sky / TODSkyProvider sun light is not available (not in raid/scene).");
            }
            _sunIntensityOverride = value;
            if (!_preCullHooked)
            {
                Camera.onPreCull += OnPreCullApplySunIntensity;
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
        if (_preCullHooked)
        {
            Camera.onPreCull -= OnPreCullApplySunIntensity;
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
    // Mutator 1: unity:QualitySettings.*
    // -------------------------------------------------------------------------

    private sealed class SavedShadowCascadesState
    {
        public int Cascades;
        public float Cascade2Split;
        public Vector3 Cascade4Split;
        public bool SingleCascadeKw;
        public bool SplitSpheresDisabledKw;
    }

    private sealed class SavedShadowDistanceState
    {
        public float Distance;
        public EnvironmentManager EnvMgr;
        public bool PrevLongShadowsCorrection;
    }

    private sealed class UnityQualityMutator : IMutatorHandler
    {
        public string Prefix => "unity:QualitySettings.";
        public string Description => "Unity QualitySettings mutator (shadowCascades with EFT split/keyword safety, shadowDistance with EnvironmentManager guard, shadowResolution, shadows, lodBias, maximumLODLevel, pixelLightCount, vSyncCount).";

        public bool CanHandle(string target)
        {
            if (string.IsNullOrEmpty(target) || !target.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string prop = target.Substring(Prefix.Length);
            return SupportedUnityQualityProps.Contains(prop);
        }

        public object Get(string target)
        {
            string prop = target.Substring(Prefix.Length);
            switch (prop.ToLowerInvariant())
            {
                case "shadowcascades":
                    return new SavedShadowCascadesState
                    {
                        Cascades = QualitySettings.shadowCascades,
                        Cascade2Split = QualitySettings.shadowCascade2Split,
                        Cascade4Split = QualitySettings.shadowCascade4Split,
                        SingleCascadeKw = Shader.IsKeywordEnabled(SingleCascadeKeyword),
                        SplitSpheresDisabledKw = Shader.IsKeywordEnabled(SplitSpheresDisabledKeyword)
                    };
                case "shadowdistance":
                    var envMgr = EnvironmentManager.Instance;
                    return new SavedShadowDistanceState
                    {
                        Distance = QualitySettings.shadowDistance,
                        EnvMgr = envMgr,
                        PrevLongShadowsCorrection = envMgr != null && envMgr.EnableLongShadowsCorrection
                    };
                case "shadowresolution":
                    return QualitySettings.shadowResolution;
                case "shadows":
                    return QualitySettings.shadows;
                case "lodbias":
                    return QualitySettings.lodBias;
                case "maximumlodlevel":
                    return QualitySettings.maximumLODLevel;
                case "pixellightcount":
                    return QualitySettings.pixelLightCount;
                case "vsynccount":
                    return QualitySettings.vSyncCount;
                default:
                    throw new ArgumentException($"Unsupported Unity QualitySettings property '{prop}'.");
            }
        }

        public void Set(string target, JToken value)
        {
            string prop = target.Substring(Prefix.Length);
            switch (prop.ToLowerInvariant())
            {
                case "shadowcascades":
                {
                    int cascades = Convert.ToInt32(CoreDomain.ConvertTokenToType(value, typeof(int)), CultureInfo.InvariantCulture);
                    if (cascades is not (0 or 1 or 2 or 4))
                    {
                        throw new ArgumentException($"Invalid shadowCascades value '{cascades}'. Unity only supports 0, 1, 2, or 4.");
                    }
                    if (cascades == 2)
                    {
                        // EFT High/Ultra presets leave shadowCascade2Split == 0f; set Medium's 0.33f split.
                        QualitySettings.shadowCascade2Split = TwoCascadeSplitValue;
                        Shader.DisableKeyword(SingleCascadeKeyword);
                        Shader.DisableKeyword(SplitSpheresDisabledKeyword);
                    }
                    else if (cascades <= 1)
                    {
                        // Match EFT QualityLevelPreset._low shader keywords for single-cascade (0 or 1) sampling.
                        Shader.EnableKeyword(SplitSpheresDisabledKeyword);
                        Shader.EnableKeyword(SingleCascadeKeyword);
                    }
                    else if (cascades == 4)
                    {
                        if (QualitySettings.shadowCascade4Split == Vector3.zero)
                        {
                            QualitySettings.shadowCascade4Split = DefaultFourCascadeSplit;
                        }
                        Shader.DisableKeyword(SingleCascadeKeyword);
                        Shader.DisableKeyword(SplitSpheresDisabledKeyword);
                    }
                    QualitySettings.shadowCascades = cascades;
                    break;
                }
                case "shadowdistance":
                {
                    float dist = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    // Prevent EnvironmentManager.Update() from overwriting QualitySettings.shadowDistance every frame.
                    var envMgr = EnvironmentManager.Instance;
                    if (envMgr != null)
                    {
                        envMgr.EnableLongShadowsCorrection = false;
                    }
                    QualitySettings.shadowDistance = Math.Max(0f, dist);
                    break;
                }
                case "shadowresolution":
                    QualitySettings.shadowResolution = (ShadowResolution)CoreDomain.ConvertTokenToType(value, typeof(ShadowResolution));
                    break;
                case "shadows":
                    QualitySettings.shadows = (ShadowQuality)CoreDomain.ConvertTokenToType(value, typeof(ShadowQuality));
                    break;
                case "lodbias":
                    QualitySettings.lodBias = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    break;
                case "maximumlodlevel":
                    QualitySettings.maximumLODLevel = Convert.ToInt32(CoreDomain.ConvertTokenToType(value, typeof(int)), CultureInfo.InvariantCulture);
                    break;
                case "pixellightcount":
                    QualitySettings.pixelLightCount = Convert.ToInt32(CoreDomain.ConvertTokenToType(value, typeof(int)), CultureInfo.InvariantCulture);
                    break;
                case "vsynccount":
                    QualitySettings.vSyncCount = Convert.ToInt32(CoreDomain.ConvertTokenToType(value, typeof(int)), CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new ArgumentException($"Unsupported Unity QualitySettings property '{prop}'.");
            }
        }

        public void Restore(string target, object savedState)
        {
            string prop = target.Substring(Prefix.Length);
            switch (prop.ToLowerInvariant())
            {
                case "shadowcascades":
                    if (savedState is SavedShadowCascadesState sc)
                    {
                        QualitySettings.shadowCascades = sc.Cascades;
                        QualitySettings.shadowCascade2Split = sc.Cascade2Split;
                        QualitySettings.shadowCascade4Split = sc.Cascade4Split;
                        SetKeyword(SingleCascadeKeyword, sc.SingleCascadeKw);
                        SetKeyword(SplitSpheresDisabledKeyword, sc.SplitSpheresDisabledKw);
                    }
                    else if (savedState is int c)
                    {
                        QualitySettings.shadowCascades = c;
                    }
                    break;
                case "shadowdistance":
                    if (savedState is SavedShadowDistanceState sd)
                    {
                        QualitySettings.shadowDistance = sd.Distance;
                        if (sd.EnvMgr != null)
                        {
                            sd.EnvMgr.EnableLongShadowsCorrection = sd.PrevLongShadowsCorrection;
                        }
                    }
                    else if (savedState is float d)
                    {
                        QualitySettings.shadowDistance = d;
                    }
                    break;
                case "shadowresolution":
                    if (savedState is ShadowResolution sr) QualitySettings.shadowResolution = sr;
                    break;
                case "shadows":
                    if (savedState is ShadowQuality sq) QualitySettings.shadows = sq;
                    break;
                case "lodbias":
                    if (savedState is float lb) QualitySettings.lodBias = lb;
                    break;
                case "maximumlodlevel":
                    if (savedState is int ml) QualitySettings.maximumLODLevel = ml;
                    break;
                case "pixellightcount":
                    if (savedState is int plc) QualitySettings.pixelLightCount = plc;
                    break;
                case "vsynccount":
                    if (savedState is int vs) QualitySettings.vSyncCount = vs;
                    break;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Mutator 2: eft:* (render/shadows/weather targets only)
    // -------------------------------------------------------------------------

    private sealed class SavedDistantShadowState
    {
        public DistantShadow Instance;
        public bool WasEnabled;
        public bool WasActiveAndEnabled;
    }

    private sealed class SavedWeatherState
    {
        public WeatherController Controller;
        public bool WasDebugEnabled;
        public float CloudDensity;
        public float Fog;
        public float Rain;
        public float WindMagnitude;
        public DateTime DebugDateTime;
        public bool HasTodDateTime;
        public DateTime PrevTodCycleDateTime;
        public DateTime PrevTodGameDateTime;
        public bool HasLockCurrentTime;
        public bool PrevLockCurrentTime;
    }

    private sealed class EftRenderMutator : IMutatorHandler
    {
        private readonly RenderShadowsDomain _owner;

        public EftRenderMutator(RenderShadowsDomain owner)
        {
            _owner = owner;
        }

        public string Prefix => "eft:";
        public string Description => "EFT SunLight, DistantShadow, and WeatherDebug mutators (eft:SunLight.*, eft:DistantShadow.enabled, eft:Weather.*).";

        // Strictly match only our own EFT render/weather keys so sibling domains (e.g. eft:Bots.PauseAI) are never swallowed.
        public bool CanHandle(string target)
            => !string.IsNullOrEmpty(target) && SupportedEftRenderTargets.Contains(target);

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
                    var ds = FindDistantShadow();
                    return new SavedDistantShadowState
                    {
                        Instance = ds,
                        WasEnabled = ds != null && ds.enabled,
                        WasActiveAndEnabled = ds != null && ds.isActiveAndEnabled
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

        public void Set(string target, JToken value)
        {
            switch (target.ToLowerInvariant())
            {
                case "eft:sunlight.shadows":
                {
                    var sun = RequireSunLight();
                    if (value != null && value.Type == JTokenType.Boolean)
                    {
                        sun.shadows = value.Value<bool>() ? LightShadows.Soft : LightShadows.None;
                    }
                    else
                    {
                        sun.shadows = (LightShadows)CoreDomain.ConvertTokenToType(value, typeof(LightShadows));
                    }
                    break;
                }
                case "eft:sunlight.shadowresolution":
                {
                    var sun = RequireSunLight();
                    sun.shadowResolution = (UnityEngine.Rendering.LightShadowResolution)
                        CoreDomain.ConvertTokenToType(value, typeof(UnityEngine.Rendering.LightShadowResolution));
                    break;
                }
                case "eft:sunlight.intensity":
                {
                    float intensity = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    _owner.SetSunIntensityOverride(intensity);
                    break;
                }
                case "eft:distantshadow.enabled":
                {
                    bool enable = Convert.ToBoolean(CoreDomain.ConvertTokenToType(value, typeof(bool)), CultureInfo.InvariantCulture);
                    var ds = FindDistantShadow();
                    if (ds != null)
                    {
                        SetDistantShadowEnabledSafe(ds, enable);
                    }
                    break;
                }
                case "eft:weather.clouddensity":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.CloudDensity = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    ForceSunRecalculateNextFrame();
                    break;
                }
                case "eft:weather.fog":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.Fog = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    break;
                }
                case "eft:weather.rain":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.Rain = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    break;
                }
                case "eft:weather.windmagnitude":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    wc.WeatherDebug.WindMagnitude = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    break;
                }
                case "eft:weather.hour":
                {
                    var wc = RequireWeatherController();
                    EnsureWeatherDebugActive(wc);
                    float hour = Convert.ToSingle(CoreDomain.ConvertTokenToType(value, typeof(float)), CultureInfo.InvariantCulture);
                    wc.WeatherDebug.SetHour(hour);
                    ApplyDebugDateAndForceSunUpdate(wc);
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
                    if (sun != null && savedState is UnityEngine.Rendering.LightShadowResolution lsr) sun.shadowResolution = lsr;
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
                    if (savedState is SavedDistantShadowState s && s.Instance != null)
                    {
                        if (!s.WasEnabled)
                        {
                            SetDistantShadowEnabledSafe(s.Instance, false);
                        }
                        else if (s.WasActiveAndEnabled && s.Instance.gameObject.activeInHierarchy)
                        {
                            SetDistantShadowEnabledSafe(s.Instance, true);
                        }
                        else
                        {
                            // GameObject was inactive (e.g. BSG DisableFeature()); restore component flag without enabling keywords.
                            s.Instance.enabled = s.WasEnabled;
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
        bool fastMode = query != null
            && query.TryGetValue("fast", out string fastVal)
            && (string.Equals(fastVal, "true", StringComparison.OrdinalIgnoreCase) || fastVal == "1");
        bool includeInactiveLights = !fastMode
            || (query != null && query.TryGetValue("include_inactive_lights", out string incVal)
                && (string.Equals(incVal, "true", StringComparison.OrdinalIgnoreCase) || incVal == "1"));

        var refPos = GetReferencePosition();
        var sky = MonoBehaviourSingleton<TOD_Sky>.Instantiated ? MonoBehaviourSingleton<TOD_Sky>.Instance : null;
        ITODSky todFallback = sky == null && TODSkyProvider.IsAvailable ? TODSkyProvider.Instance : null;
        var sunLight = sky != null && sky.Components != null
            ? sky.Components.LightSource
            : todFallback?.LightObject;
        var envMgr = EnvironmentManager.Instance;
        var ds = FindDistantShadow(allowSceneFallback: !fastMode);

        // 1. Directional sun/moon light state
        object sunState = null;
        if (sky != null)
        {
            sunState = new
            {
                is_day = sky.IsDay,
                is_night = sky.IsNight,
                hour = sky.Cycle != null ? (float?)sky.Cycle.Hour : null,
                sun_alt_deg = Math.Round(Mathf.Asin(Mathf.Clamp(sky.SunDirection.y, -1f, 1f)) * Mathf.Rad2Deg, 2),
                moon_alt_deg = Math.Round(Mathf.Asin(Mathf.Clamp(sky.MoonDirection.y, -1f, 1f)) * Mathf.Rad2Deg, 2),
                sun_direction = new { x = Math.Round(sky.SunDirection.x, 4), y = Math.Round(sky.SunDirection.y, 4), z = Math.Round(sky.SunDirection.z, 4) },
                light_direction = new { x = Math.Round(sky.LightDirection.x, 4), y = Math.Round(sky.LightDirection.y, 4), z = Math.Round(sky.LightDirection.z, 4) },
                lerp_value = Math.Round(sky.LerpValue, 4),
                sun_visibility = Math.Round(sky.SunVisibility, 4),
                clear_sky = Math.Round(sky.ClearSky, 4),
                update_interval = sky.UpdateInterval,
                light = sunLight != null ? new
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
                } : null
            };
        }
        else if (todFallback != null)
        {
            sunState = new
            {
                is_day = todFallback.IsDay,
                is_night = todFallback.IsNight,
                hour = todFallback.Cycle != null ? (float?)todFallback.Cycle.Hour : null,
                sun_alt_deg = Math.Round(Mathf.Asin(Mathf.Clamp(todFallback.SunDirection.y, -1f, 1f)) * Mathf.Rad2Deg, 2),
                moon_alt_deg = (double?)null,
                sun_direction = new { x = Math.Round(todFallback.SunDirection.x, 4), y = Math.Round(todFallback.SunDirection.y, 4), z = Math.Round(todFallback.SunDirection.z, 4) },
                light_direction = (object)null,
                lerp_value = (double?)null,
                sun_visibility = Math.Round(todFallback.SunVisibility, 4),
                clear_sky = Math.Round(todFallback.ClearSky, 4),
                update_interval = todFallback.UpdateInterval,
                light = sunLight != null ? new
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
                } : null
            };
        }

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

        // 3. DistantShadow state
        object distantShadowState = ds != null ? (object)new
        {
            present = true,
            enabled = ds.enabled,
            active = ds.gameObject.activeInHierarchy,
            game_object = ds.gameObject.name,
            shadow_pixels_size = ds.ShadowPixelsSize,
            global_shadow_half_size = ds.GlobalShadowHalfSize,
            objects_per_frame = ds.ObjectsPerFrame,
            objects_to_render_info = DistantShadow.ObjectsToRenderInfo,
            objects_to_render_per_frame_info = DistantShadow.ObjectsToRenderPerFrameInfo,
            last_time_to_update_s = Math.Round(DistantShadow.LastTimeToUpdateInfo, 3),
            current_mask_resolution = ds.CurrentMaskResolution.ToString(),
            pre_compute_mask = ds.PreComputeMask,
            enable_shadows_blend = ds.EnableShadowsBlend,
            enable_distant_shadow_keyword = ds.EnableDistantShadowKeyword,
            enable_distant_shadow_pcf = ds.EnableDistantShadowPCF,
            blend_time = ds.BlendTime,
            render_list_count = ds._renderList != null ? ds._renderList.Count : 0
        } : new { present = false };

        // 4. All Lights (active-only in fast F10 replay mode; active + inactive on explicit /snapshot/shadows)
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

        for (int i = 0; i < allLights.Length; i++)
        {
            var l = allLights[i];
            if (l == null) continue;
            totalLightsIncludingInactive++;
            uint mask = unchecked((uint)l.cullingMask);
            combinedAllLightsMask |= mask;
            bool isShadowCaster = l.shadows != LightShadows.None || l.type == LightType.Directional;
            if (isShadowCaster)
            {
                combinedAllShadowMask |= mask;
            }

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
            if (isShadowCaster)
            {
                combinedActiveShadowMask |= mask;
            }
            if (ReferenceEquals(l, sunLight)) continue;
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
                    note = "Full per-renderer shadow caster census is skipped during F10 replay to avoid main-thread stalls; query /snapshot/shadows for the complete census."
                }
            };
        }

        // 5. Shadow Caster Census across all active Renderers
        var lodRenderers = new HashSet<Renderer>();
        var lodGroups = UnityEngine.Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        for (int i = 0; i < lodGroups.Length; i++)
        {
            var lg = lodGroups[i];
            if (lg == null) continue;
            var lods = lg.GetLODs();
            for (int j = 0; j < lods.Length; j++)
            {
                var arr = lods[j].renderers;
                if (arr == null) continue;
                for (int k = 0; k < arr.Length; k++)
                {
                    if (arr[k] != null) lodRenderers.Add(arr[k]);
                }
            }
        }

        var pcRenderers = new HashSet<Renderer>();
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
                        if (bg.renderers[k] != null) pcRenderers.Add(bg.renderers[k]);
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
            if (mode == UnityEngine.Rendering.ShadowCastingMode.Off) continue;

            totalShadowCasters++;
            bool visible = r.isVisible;
            if (visible) visibleShadowCasters++;

            switch (mode)
            {
                case UnityEngine.Rendering.ShadowCastingMode.On: modeOn++; break;
                case UnityEngine.Rendering.ShadowCastingMode.TwoSided: modeTwoSided++; break;
                case UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly: modeShadowsOnly++; break;
            }

            string rType = r.GetType().Name;
            byRendererType.TryGetValue(rType, out int rTypeCount);
            byRendererType[rType] = rTypeCount + 1;

            bool inLod = lodRenderers.Contains(r);
            bool inPc = pcRenderers.Contains(r);
            if (inLod) inLodCount++;
            if (inPc) inPcCount++;
            if (inLod && inPc) inBothCount++;

            int layer = r.gameObject.layer;
            if (layer >= 0 && layer < 32)
            {
                var lb = layerBuckets[layer];
                lb.Count++;
                if (mode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly) lb.ShadowsOnly++;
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
            int rq = sharedMat != null ? sharedMat.renderQueue : (int)UnityEngine.Rendering.RenderQueue.Geometry;

            if (!byShader.TryGetValue(shaderName, out var sb))
            {
                sb = new ShaderBucket { Shader = shaderName };
                byShader[shaderName] = sb;
            }
            sb.Count++;
            if (mode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly) sb.ShadowsOnly++;
            if (visible) sb.VisibleNow++;
            if (rq < sb.MinRenderQueue) sb.MinRenderQueue = rq;
            if (rq > sb.MaxRenderQueue) sb.MaxRenderQueue = rq;

            string objName = r.gameObject.name;
            string modeStr = mode.ToString();
            string offenderKey = $"{layer}|{modeStr}|{objName}";
            if (!byOffender.TryGetValue(offenderKey, out var ob))
            {
                ob = new OffenderBucket
                {
                    Name = objName,
                    Layer = layer,
                    Mode = modeStr,
                    Shader = shaderName
                };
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

        var topOffenders = byOffender.Values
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
            .ToArray();

        var topShaders = byShader.Values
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
            .ToArray();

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
                top_offenders = topOffenders,
                top_shaders = topShaders
            }
        };
    }

    private object SnapshotScene(Dictionary<string, string> query)
    {
        bool fastMode = query != null && query.TryGetValue("fast", out string fastVal) &&
            (fastVal == "1" || string.Equals(fastVal, "true", StringComparison.OrdinalIgnoreCase));
        var refPos = GetReferencePosition();

        // 1. Active cameras + per-mod GPU hook/resource footprint
        var cams = Camera.allCameras;
        Camera activeMainCam = Camera.main;
        var camList = new List<object>(cams.Length);
        var modGpuCams = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var modGpuHooks = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var modGpuEffects = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var modGpuRtBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var modGpuNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void NoteModGpuName(ModOwnerInfo o)
        {
            if (o.IsPlugin && !modGpuNames.ContainsKey(o.ModGuid))
                modGpuNames[o.ModGuid] = o.ModName ?? o.ModGuid;
        }

        foreach (var cam in cams.OrderBy(c => c.depth))
        {
            if (cam == null) continue;

            float[] cullDists = cam.layerCullDistances;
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
            bool isBaseGameCam = cam == activeMainCam ||
                string.Equals(cam.name, "FPS Camera", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cam.name, "BaseOpticCamera", StringComparison.OrdinalIgnoreCase);
            if (!isBaseGameCam)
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

            var cmdBuffers = new List<object>();
            for (int i = 0; i < AllCameraEvents.Length; i++)
            {
                var evt = AllCameraEvents[i];
                UnityEngine.Rendering.CommandBuffer[] cbs = cam.GetCommandBuffers(evt);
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

            // Temporal / upscaler metadata for shader & TAA/NRD/XeGTAO diagnostics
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

            object ssaaInfo = null;
            try
            {
                var ssaa = cam.GetComponent<SSAA>();
                if (ssaa != null)
                {
                    ssaaInfo = new
                    {
                        enabled = ssaa.enabled,
                        input_w = ssaa.GetInputWidth(),
                        input_h = ssaa.GetInputHeight(),
                        output_w = ssaa.GetOutputWidth(),
                        output_h = ssaa.GetOutputHeight(),
                        ss_ratio = Math.Round(ssaa.GetCurrentSSRatio(), 4),
                        dlss_on = ssaa.UsesDLSSUpscaler(),
                        fsr_on = ssaa.UsesFSRUpscaler(),
                        fsr2_on = ssaa.UsesFSR2Upscaler(),
                        fsr3_on = ssaa.UsesFSR3Upscaler()
                    };
                }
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
                    jitter_y = jitterY,
                    ssaa = ssaaInfo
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

        // 2. Active PostProcessLayers & PostProcessVolumes (never call vol.profile unless already instantiated!)
        // In fast mode (F10 replay), read directly from active cameras and PostProcessManager.m_Volumes
        // instead of full-scene FindObjectsByType scans (saves ~150-220 ms on large maps like Shoreline/Streets).
        IEnumerable<PostProcessLayer> rawPpLayers;
        if (fastMode)
        {
            var camLayers = new List<PostProcessLayer>(cams.Length);
            for (int i = 0; i < cams.Length; i++)
            {
                var c = cams[i];
                if (c == null) continue;
                var ppl = c.GetComponent<PostProcessLayer>();
                if (ppl != null) camLayers.Add(ppl);
            }
            rawPpLayers = camLayers;
        }
        else
        {
            rawPpLayers = UnityEngine.Object.FindObjectsByType<PostProcessLayer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        }

        var ppLayers = rawPpLayers
            .Where(l => l != null)
            .Select(l => new
            {
                game_object = l.gameObject.name,
                enabled = l.enabled,
                antialiasing_mode = l.antialiasingMode.ToString(),
                volume_layer = l.volumeLayer.value,
                stop_nan_propagation = l.stopNaNPropagation,
                final_blit_to_camera_target = l.finalBlitToCameraTarget,
                compute_auto_exposure = l.computeAutoExposure,
                break_before_color_grading = l.breakBeforeColorGrading
            })
            .ToArray();

        IEnumerable<PostProcessVolume> rawPpVolumes = null;
        try
        {
            PostProcessManager mgr = PostProcessManagerInstanceField != null
                ? PostProcessManagerInstanceField.GetValue(null) as PostProcessManager
                : PostProcessManager.instance;
            if (mgr != null && PostProcessManagerVolumesField?.GetValue(mgr) is IList<PostProcessVolume> registeredVols)
            {
                rawPpVolumes = registeredVols;
            }
            else if (mgr == null && fastMode)
            {
                rawPpVolumes = Array.Empty<PostProcessVolume>();
            }
        }
        catch { }

        if (rawPpVolumes == null)
        {
            rawPpVolumes = fastMode
                ? Array.Empty<PostProcessVolume>()
                : UnityEngine.Object.FindObjectsByType<PostProcessVolume>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        }

        var ppVolumes = rawPpVolumes
            .Where(v => v != null)
            .Select(v =>
            {
                bool instantiated = v.HasInstantiatedProfile();
                PostProcessProfile prof = instantiated ? v.profile : v.sharedProfile;
                object[] effects = (prof != null && prof.settings != null)
                    ? prof.settings
                        .Where(s => s != null)
                        .Select(s =>
                        {
                            var eo = ModOwnership.ResolveType(s.GetType());
                            if (eo.IsPlugin && v.enabled && s.active && s.enabled != null && s.enabled.value)
                            {
                                NoteModGpuName(eo);
                                if (!modGpuEffects.TryGetValue(eo.ModGuid, out var elist))
                                {
                                    elist = new List<string>();
                                    modGpuEffects[eo.ModGuid] = elist;
                                }
                                elist.Add(s.GetType().Name);
                            }
                            return (object)new
                            {
                                type = s.GetType().Name,
                                assembly = eo.AssemblyName,
                                mod_guid = eo.IsPlugin ? eo.ModGuid : null,
                                active = s.active,
                                enabled = s.enabled != null && s.enabled.value,
                                override_state = s.enabled != null && s.enabled.overrideState
                            };
                        })
                        .ToArray()
                    : Array.Empty<object>();

                string volOwnerGuid = null;
                try
                {
                    var vbs = v.GetComponents<MonoBehaviour>();
                    bool hasGameOnVol = false;
                    for (int vi = 0; vi < vbs.Length; vi++)
                    {
                        if (vbs[vi] == null) continue;
                        var vo = ModOwnership.ResolveType(vbs[vi].GetType());
                        if (string.Equals(vo.Category, "game", StringComparison.Ordinal))
                        {
                            hasGameOnVol = true;
                            break;
                        }
                        if (volOwnerGuid == null && vo.IsPlugin)
                        {
                            volOwnerGuid = vo.ModGuid;
                        }
                    }
                    if (hasGameOnVol) volOwnerGuid = null;
                }
                catch { }

                return new
                {
                    game_object = v.gameObject.name,
                    enabled = v.enabled,
                    owner_mod_guid = volOwnerGuid,
                    layer = v.gameObject.layer,
                    layer_name = LayerMask.LayerToName(v.gameObject.layer),
                    is_global = v.isGlobal,
                    weight = Math.Round(v.weight, 3),
                    priority = v.priority,
                    blend_distance = v.blendDistance,
                    profile_name = prof != null ? prof.name : null,
                    has_instantiated_profile = instantiated,
                    effects
                };
            })
            .ToArray();

        // 3. ReflectionProbes (skip full-scene scan in fast F10 replay mode; available on full /snapshot/scene)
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
        var rts = SharedRenderTexturesForBundle ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
        long totalRtBytes = 0;
        int createdRtCount = 0;
        var rtRows = new List<(long Bytes, object Info)>(rts.Length);
        var rtTuples = new List<(string Name, int Width, int Height, bool Created, long Bytes)>(rts.Length);
        var sceneAnomalies = new List<string>();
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

        // 5. Culling & camera-anchor diagnostics (occlusion culling, active terrains, DisablerCullingObject, cam-to-player distance)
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
        catch
        {
            camToPlayerDistM = null;
        }

        var activeTerrains = new List<object>();
        try
        {
            Terrain[] terrains = Terrain.activeTerrains;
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

        int dcoTotal = 0;
        int dcoEnabled = 0;
        int dcoHasEntered = 0;
        int dcoLocked = 0;
        try
        {
            bool readFromSystem = false;
            if (Singleton<IComponentSystem<DisablerCullingObjectBase>>.Instantiated)
            {
                var dcoSys = Singleton<IComponentSystem<DisablerCullingObjectBase>>.Instance;
                if (dcoSys != null && !(dcoSys is UnityEngine.Object dcoSysObj && dcoSysObj == null))
                {
                    if (!_dcoComponentsFieldResolved)
                    {
                        _dcoComponentsFieldResolved = true;
                        for (Type t = dcoSys.GetType(); t != null; t = t.BaseType)
                        {
                            var fi = t.GetField("Components", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                            if (fi != null)
                            {
                                _dcoComponentsField = fi;
                                break;
                            }
                        }
                    }

                    if (_dcoComponentsField?.GetValue(dcoSys) is IList<DisablerCullingObjectBase> list)
                    {
                        readFromSystem = true;
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (list[i] is DisablerCullingObject dco && dco != null)
                            {
                                dcoTotal++;
                                if (dco.enabled) dcoEnabled++;
                                if (dco.HasEntered) dcoHasEntered++;
                                if (dco._lockState) dcoLocked++;
                            }
                        }
                    }
                }
            }

            if (!readFromSystem && !fastMode)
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
        bool pcLockContended = false;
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
            PerfectCullingCrossSceneSampler sampler = pcExists ? PerfectCullingCrossSceneSampler.Instance : null;
            PerfectCullingAdaptiveGrid adaptiveGrid = PerfectCullingAdaptiveGrid.Instance;
            pcAdaptiveGridReady = adaptiveGrid != null && adaptiveGrid.RuntimeBVH != null;
            // Passive snapshot: check IsCompleted only, never call .Complete().
            pcJobInFlight = sampler != null && !sampler._recomputeVisibilityJobHandle.IsCompleted;

            if (inRaid && !isHeadless && pcExists && pcAdaptiveGridReady)
            {
                pcCellId = PerfectCullingCrossSceneSampler._cullingCellId;
                object cellLock = PerfectCullingCrossSceneSampler.kSetCullingCellLock;
                if (cellLock != null)
                {
                    bool lockTaken = false;
                    try
                    {
                        System.Threading.Monitor.TryEnter(cellLock, 0, ref lockTaken);
                        if (lockTaken)
                        {
                            pcActiveCellNull = PerfectCullingCrossSceneSampler._activeCell == null;
                        }
                        else
                        {
                            pcLockContended = true;
                        }
                    }
                    finally
                    {
                        if (lockTaken) System.Threading.Monitor.Exit(cellLock);
                    }
                }

                if (!pcJobInFlight)
                {
                    int rawOverlap = PerfectCullingCrossSceneSampler._numOverlapCells;
                    pcOverlapCells = rawOverlap > 0 ? rawOverlap : 0;
                    int allowed = 0;
                    bool[] snapArr = PerfectCullingCrossSceneSampler.kTempOverlapSnapAllowed;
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

            List<ScreenDistanceSwitcher> allSwitchers = ScreenDistanceSwitcher.AllSwitchers;
            if (allSwitchers != null)
            {
                for (int i = 0; i < allSwitchers.Count; i++)
                {
                    ScreenDistanceSwitcher sw = allSwitchers[i];
                    if (sw == null) continue;
                    screenSwitchersTotal++;
                    if (sw.IsVisible) screenSwitchersShowingProxy++;
                }
            }
        }
        catch { }

        return new
        {
            fast_mode = fastMode,
            anomaly_count = sceneAnomalies.Count,
            anomalies = sceneAnomalies,
            cameras = camList,
            culling = new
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
                perfect_culling_lock_contended = pcLockContended,
                perfect_culling_cell_id = pcCellId,
                perfect_culling_active_cell_null = pcActiveCellNull,
                perfect_culling_overlap_cells = pcOverlapCells,
                perfect_culling_snap_allowed = pcSnapAllowed,
                perfect_culling_lod_bias = pcLodBias,
                screen_switchers_total = screenSwitchersTotal,
                screen_switchers_showing_proxy = screenSwitchersShowingProxy
            },
            post_process_layers = ppLayers,
            post_process_volumes = ppVolumes,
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
                    render_hooks = modGpuHooks.TryGetValue(g, out var hl) ? hl.Take(12).ToArray() : Array.Empty<string>(),
                    post_process_effects = modGpuEffects.TryGetValue(g, out var el) ? el.Distinct().Take(12).ToArray() : Array.Empty<string>()
                })
                .ToArray(),
            graphics_mods = ReflectionBridge.GetGraphicsModStates()
        };
    }

    // -------------------------------------------------------------------------
    // Actions: weather/set, weather/lock
    // -------------------------------------------------------------------------

    private object ActionWeatherSet(JObject body)
    {
        var wc = RequireWeatherController();
        EnsureWeatherDebugActive(wc);
        var wd = wc.WeatherDebug;

        float? cloudDensity = body?.Value<float?>("cloud_density");
        float? fog = body?.Value<float?>("fog");
        float? rain = body?.Value<float?>("rain");
        float? windMag = body?.Value<float?>("wind_magnitude");
        float? hour = body?.Value<float?>("hour");

        if (cloudDensity.HasValue)
        {
            wd.CloudDensity = cloudDensity.Value;
            ForceSunRecalculateNextFrame();
        }
        if (fog.HasValue) wd.Fog = fog.Value;
        if (rain.HasValue) wd.Rain = rain.Value;
        if (windMag.HasValue) wd.WindMagnitude = windMag.Value;
        if (hour.HasValue)
        {
            wd.SetHour(hour.Value);
            ApplyDebugDateAndForceSunUpdate(wc);
            if (_weatherLocked)
            {
                _hourModifiedWhileLocked = true;
            }
        }

        EventBus.Emit("weather_set", "render_shadows", new
        {
            cloud_density = wd.CloudDensity,
            fog = wd.Fog,
            rain = wd.Rain,
            wind_magnitude = wd.WindMagnitude,
            hour = wd.GetHour()
        });

        return new
        {
            debug_enabled = wd.Enabled,
            cloud_density = wd.CloudDensity,
            fog = wd.Fog,
            rain = wd.Rain,
            wind_magnitude = wd.WindMagnitude,
            hour = wd.GetHour()
        };
    }

    private object ActionWeatherLock(JObject body)
    {
        bool locked = body?.Value<bool?>("locked") ?? true;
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
                EventBus.Emit("weather_lock", "render_shadows", new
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
                EventBus.Emit("weather_lock", "render_shadows", new { locked = false });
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
    // Probe Preset: shadow_hooks
    // -------------------------------------------------------------------------

    private static ProbeSpec CreateShadowHooksProbe()
    {
        // Verified against EFT 0.16.9.40743 Assembly-CSharp decomp:
        // DistantShadow uses Update() + SetupComputeShadowMaskCommandBuffer(),
        // TOD_Sky uses LateUpdate(), WeatherController uses LateUpdate(), ToDController uses Update().
        return new ProbeSpec
        {
            Name = "shadow_hooks",
            DurationSec = 5.0f,
            CaptureCallers = false,
            Targets = new List<ProbeTargetSpec>
            {
                new() { Assembly = "Assembly-CSharp", Type = "DistantShadow", Method = "Update", Label = "DistantShadow.Update" },
                new() { Assembly = "Assembly-CSharp", Type = "DistantShadow", Method = "SetupComputeShadowMaskCommandBuffer", Label = "DistantShadow.SetupComputeShadowMaskCommandBuffer" },
                new() { Assembly = "Assembly-CSharp", Type = "TOD_Sky", Method = "LateUpdate", Label = "TOD_Sky.LateUpdate" },
                new() { Assembly = "Assembly-CSharp", Type = "EFT.Weather.WeatherController", Method = "LateUpdate", Label = "WeatherController.LateUpdate" },
                new() { Assembly = "Assembly-CSharp", Type = "EFT.Weather.ToDController", Method = "Update", Label = "ToDController.Update" }
            }
        };
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void SetKeyword(string keyword, bool enabled)
    {
        if (enabled) Shader.EnableKeyword(keyword);
        else Shader.DisableKeyword(keyword);
    }

    private static Light GetSunLight()
    {
        if (MonoBehaviourSingleton<TOD_Sky>.Instantiated)
        {
            var sky = MonoBehaviourSingleton<TOD_Sky>.Instance;
            if (sky != null && sky.Components != null) return sky.Components.LightSource;
        }
        if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
        {
            return TODSkyProvider.Instance.LightObject;
        }
        return null;
    }

    private static Light RequireSunLight()
    {
        return GetSunLight() ?? throw new InvalidOperationException("TOD_Sky / TODSkyProvider sun light is not available (not in raid/scene).");
    }

    private static WeatherController RequireWeatherController()
    {
        var wc = WeatherController.Instance;
        if (wc == null || wc.WeatherDebug == null)
        {
            throw new InvalidOperationException("EFT.Weather.WeatherController.Instance is not available.");
        }
        return wc;
    }

    private static DistantShadow FindDistantShadow(bool allowSceneFallback = true)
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

    private static void SetDistantShadowEnabledSafe(DistantShadow ds, bool enable)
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

    private static void ApplyDebugDateAndForceSunUpdate(WeatherController wc)
    {
        wc.SetDebugDate();
        if (TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
        {
            var curTime = TODSkyProvider.Instance.CurrentTime;
            var gdt = curTime?.GameDateTime;
            if (gdt != null && gdt.Locked && wc.WeatherDebug?.Date != null)
            {
                gdt.ResetForce(wc.WeatherDebug.Date.DateTime);
            }
        }
        ForceSunRecalculateNextFrame();
    }

    private static void ForceSunRecalculateNextFrame()
    {
        if (MonoBehaviourSingleton<TOD_Sky>.Instantiated)
        {
            var sky = MonoBehaviourSingleton<TOD_Sky>.Instance;
            if (sky != null)
            {
                sky.float_5 = float.MaxValue;
            }
        }
    }

    private static SavedWeatherState SnapshotWeatherState(WeatherController wc)
    {
        var wd = wc.WeatherDebug;
        var s = new SavedWeatherState
        {
            Controller = wc,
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
                    if (curTime.GameDateTime != null)
                    {
                        s.PrevTodGameDateTime = curTime.GameDateTime.Calculate();
                    }
                    else
                    {
                        s.PrevTodGameDateTime = s.PrevTodCycleDateTime;
                    }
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

    private static void EnsureWeatherDebugActive(WeatherController wc)
    {
        var wd = wc.WeatherDebug;
        if (wd.Enabled) return;

        var curCurve = wc.WeatherCurve;
        if (curCurve != null && !ReferenceEquals(curCurve, wd))
        {
            wd.CopyParams(curCurve);
        }

        if (wd.Date != null && TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
        {
            try
            {
                var curTime = TODSkyProvider.Instance.CurrentTime;
                DateTime nowDt = (curTime != null && curTime.GameDateTime != null)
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
        if (!ReferenceEquals(s.Controller, null) && s.Controller == null)
        {
            // Saved WeatherController was destroyed on raid exit; never apply stale Raid 1 state to Raid 2.
            return;
        }

        var wc = s.Controller != null ? s.Controller : WeatherController.Instance;
        if (wc == null || wc.WeatherDebug == null) return;

        var wd = wc.WeatherDebug;
        wd.CloudDensity = s.CloudDensity;
        wd.Fog = s.Fog;
        wd.Rain = s.Rain;
        wd.WindMagnitude = s.WindMagnitude;
        if (wd.Date != null && s.DebugDateTime != default)
        {
            wd.Date.DateTime = s.DebugDateTime;
        }
        wd.Enabled = s.WasDebugEnabled;

        if (restoreLockCurrentTime && s.HasLockCurrentTime && TODSkyProvider.IsAvailable && TODSkyProvider.Instance?.CurrentTime != null)
        {
            TODSkyProvider.Instance.CurrentTime.LockCurrentTime = s.PrevLockCurrentTime;
        }

        if (restoreHour)
        {
            if (s.WasDebugEnabled)
            {
                ApplyDebugDateAndForceSunUpdate(wc);
            }
            else if (s.HasTodDateTime && TODSkyProvider.IsAvailable && TODSkyProvider.Instance != null)
            {
                try
                {
                    TODSkyProvider.Instance.Cycle.DateTime = s.PrevTodCycleDateTime;
                    var curTime = TODSkyProvider.Instance.CurrentTime;
                    if (curTime != null && curTime.GameDateTime != null)
                    {
                        if (curTime.GameDateTime.Locked)
                        {
                            curTime.GameDateTime.ResetForce(s.PrevTodGameDateTime);
                        }
                        else
                        {
                            curTime.GameDateTime.Reset(s.PrevTodGameDateTime);
                        }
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
        {
            return CameraManager.Instance.Camera.transform.position;
        }
        if (Camera.main != null) return Camera.main.transform.position;
        if (Singleton<GameWorld>.Instantiated)
        {
            var gw = Singleton<GameWorld>.Instance;
            if (gw != null && gw.MainPlayer != null)
            {
                return gw.MainPlayer.Position;
            }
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
            UnityEngine.Rendering.CommandBuffer[] cbs = light.GetCommandBuffers(evt);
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
