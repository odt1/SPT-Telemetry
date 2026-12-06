using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Settings;
using EFT.Settings.Graphics;
using EFT.Visual;
using HarmonyLib;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace OdtTelemetry.Domains;

/// <summary>
/// On-demand Texture Mipmap Streaming diagnostic snapshot ("mipstreaming") for auditing
/// Unity streaming budgets/VRAM, EngineFixes MipStreamingFix/UnityMipStreamingPatch state,
/// camera StreamingController biases, first-person weapon/attachment/hands mip levels,
/// world Texture2D streaming vs non-streaming census, and TextureQuadTree decal state.
/// </summary>
internal sealed class MipStreamingDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;

    private static readonly Func<Texture2D, bool> GetLoadAllMips = BuildLoadAllMipsGetter();
    private static ulong _prevUploadCount;
    private static float _prevUploadSampleAt = -1f;

    public string Name => "mipstreaming";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("mipstreaming", SnapshotMipStreaming);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // Purely on-demand snapshot; zero per-frame or 2 Hz overhead.
    }

    public void OnShutdown()
    {
    }

    private static Func<Texture2D, bool> BuildLoadAllMipsGetter()
    {
        try
        {
            MethodInfo getter = AccessTools.PropertyGetter(typeof(Texture2D), "loadAllMips");
            if (getter != null)
            {
                return (Func<Texture2D, bool>)Delegate.CreateDelegate(typeof(Func<Texture2D, bool>), getter);
            }
        }
        catch
        {
        }
        return null;
    }

    private static bool ReadLoadAllMips(Texture2D tex)
    {
        if (GetLoadAllMips == null || tex == null) return false;
        try { return GetLoadAllMips(tex); }
        catch { return false; }
    }

    private static object SnapshotMipStreaming(Dictionary<string, string> query)
    {
        int topN = 15;
        if (query != null && query.TryGetValue("top", out string topStr) && int.TryParse(topStr, out int parsedTop))
        {
            topN = Math.Clamp(parsedTop, 1, 100);
        }

        bool includeAll1p = query != null
            && query.TryGetValue("include_all_1p", out string all1pStr)
            && string.Equals(all1pStr, "true", StringComparison.OrdinalIgnoreCase);

        var anomalies = new List<string>();

        // 1. Unity QualitySettings & Texture streaming live state
        bool streamingActive = QualitySettings.streamingMipmapsActive;
        float budgetMb = QualitySettings.streamingMipmapsMemoryBudget;
        int maxReduction = QualitySettings.streamingMipmapsMaxLevelReduction;
        int rpf = QualitySettings.streamingMipmapsRenderersPerFrame;
        int maxIo = QualitySettings.streamingMipmapsMaxFileIORequests;
        bool addAllCameras = QualitySettings.streamingMipmapsAddAllCameras;
        int globalMipLimit = QualitySettings.globalTextureMipmapLimit;
        int uploadSliceMs = QualitySettings.asyncUploadTimeSlice;
        int uploadBufMb = QualitySettings.asyncUploadBufferSize;
        bool discardUnused = Texture.streamingTextureDiscardUnusedMips;
        bool forceLoadAll = Texture.streamingTextureForceLoadAll;
        int gpuVramMb = SystemInfo.graphicsMemorySize;

        double currentTexMb = Math.Round(Texture.currentTextureMemory / BytesPerMb, 2);
        double desiredTexMb = Math.Round(Texture.desiredTextureMemory / BytesPerMb, 2);
        double targetTexMb = Math.Round(Texture.targetTextureMemory / BytesPerMb, 2);
        double nonStreamingMb = Math.Round(Texture.nonStreamingTextureMemory / BytesPerMb, 2);
        double headroomMb = Math.Round(budgetMb - nonStreamingMb, 2);
        double deficitMb = Math.Round(Math.Max(0.0, desiredTexMb - budgetMb), 2);

        if (streamingActive && discardUnused)
            anomalies.Add("DISCARD_UNUSED_MIPS_ON");
        if (streamingActive && nonStreamingMb + 512.0 > budgetMb)
            anomalies.Add($"BUDGET_STARVED_BY_NON_STREAMING:nonStream={nonStreamingMb:F0}MB,budget={budgetMb:F0}MB");
        if (streamingActive && desiredTexMb > budgetMb + 1.0)
            anomalies.Add($"DESIRED_EXCEEDS_BUDGET:desired={desiredTexMb:F0}MB,budget={budgetMb:F0}MB");
        if (streamingActive && globalMipLimit != 0)
            anomalies.Add($"SDMODE_GLOBAL_MIP_LIMIT_STUCK:{globalMipLimit}");

        // 2. EFT graphics settings & active LevelSettings budgets
        int? eftTexQuality = null;
        bool? eftMipStreaming = null;
        int? eftMipBuf = null;
        int? eftMipIo = null;
        if (Singleton<SettingsManager>.Instantiated)
        {
            var grp = Singleton<SettingsManager>.Instance?.Graphics?.Settings;
            if (grp != null)
            {
                eftTexQuality = grp.TextureQuality.Value;
                eftMipStreaming = grp.MipStreaming.Value;
                eftMipBuf = grp.MipStreamingBufferSize.Value;
                eftMipIo = grp.MipStreamingIOCount.Value;
            }
        }

        float[] levelBudgets = null;
        if (Singleton<LevelSettings>.Instantiated && Singleton<LevelSettings>.Instance != null)
        {
            Vector4 v = Singleton<LevelSettings>.Instance.MaxMapTextureMemory;
            levelBudgets = new[] { v.x, v.y, v.z, v.w };
        }

        // 3. EngineFixes MipStreamingFix & UnityMipStreamingPatch live reflection audit
        object engineFixesInfo = InspectEngineFixes(streamingActive, uploadBufMb, anomalies);

        // 4. Camera StreamingControllers & SSAA upscaler state
        var cameras = InspectCameras(streamingActive, anomalies);

        // 5. First-person held weapon, attachments, hands, and watches texture audit
        object firstPersonInfo = InspectFirstPersonTextures(streamingActive, includeAll1p, anomalies);

        // 6. World Texture2D census (streaming vs non-streaming, degraded streaming mips, largest non-streaming)
        object worldCensus = InspectWorldTextures(topN, out double estimatedTotalGpuMb);

        // 7. TextureQuadTree static deferred decal audit
        object quadTreeInfo = InspectTextureQuadTrees(streamingActive, anomalies);

        // 8. Real WDDM VRAM usage vs budget via DXGI 1.4 (when OdtHangWatch.dll is loaded)
        object dxgiVram = null;
        if (HangWatchdog.TryQueryVramInfo(out double localUsageMb, out double localBudgetMb, out double nonlocalUsageMb, out double nonlocalBudgetMb))
        {
            dxgiVram = new
            {
                local_usage_mb = localUsageMb,
                local_budget_mb = localBudgetMb,
                nonlocal_usage_mb = nonlocalUsageMb,
                nonlocal_budget_mb = nonlocalBudgetMb,
                utilization_pct = localBudgetMb > 0.1 ? Math.Round(100.0 * localUsageMb / localBudgetMb, 1) : 0.0
            };
            if (localBudgetMb > 0.1 && localUsageMb >= localBudgetMb * 0.95)
            {
                anomalies.Add($"VRAM_OVERSUBSCRIBED:dxgi_usage={localUsageMb:F0}MB,dxgi_budget={localBudgetMb:F0}MB");
            }
        }
        else if (gpuVramMb > 0 && estimatedTotalGpuMb >= gpuVramMb * 0.95)
        {
            anomalies.Add($"VRAM_OVERSUBSCRIBED:est_gpu={estimatedTotalGpuMb:F0}MB,gpu_vram={gpuVramMb}MB");
        }

        if (streamingActive && headroomMb < 512.0 && !anomalies.Any(a => a.StartsWith("BUDGET_STARVED_BY_NON_STREAMING", StringComparison.Ordinal)))
        {
            anomalies.Add($"LOW_STREAMING_HEADROOM:headroom={headroomMb:F0}MB");
        }

        ulong uploadCount = Texture.streamingMipmapUploadCount;
        ulong pendingCount = Texture.streamingTexturePendingLoadCount;
        float nowRt = Time.realtimeSinceStartup;
        double uploadRatePerSec = 0.0;
        if (_prevUploadSampleAt >= 0f && nowRt > _prevUploadSampleAt + 0.25f && uploadCount >= _prevUploadCount)
        {
            uploadRatePerSec = (uploadCount - _prevUploadCount) / (nowRt - _prevUploadSampleAt);
        }
        else if (nowRt > 15f)
        {
            uploadRatePerSec = uploadCount / nowRt;
        }
        _prevUploadCount = uploadCount;
        _prevUploadSampleAt = nowRt;

        if (streamingActive && (uploadRatePerSec >= 60.0 || pendingCount >= 128))
        {
            anomalies.Add($"HIGH_UPLOAD_CHURN:rate={uploadRatePerSec:F1}/s,pending={pendingCount}");
        }

        return new
        {
            timestamp_utc = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            anomaly_count = anomalies.Count,
            anomalies,
            estimated_total_gpu_mb = estimatedTotalGpuMb,
            dxgi_vram = dxgiVram,
            unity = new
            {
                streaming_active = streamingActive,
                budget_mb = Math.Round(budgetMb, 2),
                max_level_reduction = maxReduction,
                renderers_per_frame = rpf,
                max_file_io_requests = maxIo,
                add_all_cameras = addAllCameras,
                global_mip_limit = globalMipLimit,
                async_upload_time_slice_ms = uploadSliceMs,
                async_upload_buffer_size_mb = uploadBufMb,
                discard_unused_mips = discardUnused,
                force_load_all = forceLoadAll,
                gpu_vram_mb = gpuVramMb
            },
            memory = new
            {
                current_texture_mb = currentTexMb,
                desired_texture_mb = desiredTexMb,
                target_texture_mb = targetTexMb,
                non_streaming_mb = nonStreamingMb,
                streaming_headroom_mb = headroomMb,
                budget_deficit_mb = deficitMb,
                estimated_total_gpu_mb = estimatedTotalGpuMb,
                streaming_texture_count = Texture.streamingTextureCount,
                non_streaming_texture_count = Texture.nonStreamingTextureCount,
                upload_count = uploadCount,
                upload_rate_per_sec = Math.Round(uploadRatePerSec, 2),
                pending_load_count = pendingCount,
                loading_count = Texture.streamingTextureLoadingCount
            },
            eft = new
            {
                texture_quality = eftTexQuality,
                mip_streaming_setting = eftMipStreaming,
                mip_buffer_setting = eftMipBuf,
                mip_io_setting = eftMipIo,
                gsc_budget_mb = Math.Round(GraphicsSettingsController.MipStreamingMemoryBudget, 2),
                gsc_max_level_reduction = GraphicsSettingsController.StreamingMipmapsMaxLevelReduction,
                sd_mode_level = GraphicsSettingsController.SDModeLevel,
                sd_mode_active = GraphicsSettingsController.ApplySDModeOnRuntime,
                level_max_map_texture_memory = levelBudgets
            },
            enginefixes = engineFixesInfo,
            cameras,
            first_person = firstPersonInfo,
            world_census = worldCensus,
            quadtrees = quadTreeInfo
        };
    }

    private static object InspectEngineFixes(bool streamingActive, int uploadBufMb, List<string> anomalies)
    {
        if (!Chainloader.PluginInfos.TryGetValue("com.odt.enginefixes", out var info) || info?.Instance == null)
        {
            return new { loaded = false };
        }

        try
        {
            Assembly asm = info.Instance.GetType().Assembly;
            Type gateType = asm.GetType("EngineFixes.Core.RuntimeGate");
            Type settingsType = asm.GetType("EngineFixes.Config.Settings");
            Type fixType = asm.GetType("EngineFixes.Systems.MipStreamingFix");
            Type nativeType = asm.GetType("EngineFixes.NativePatches.UnityMipStreamingPatch");

            bool? gateOn = ReadStatic<bool?>(gateType, "GateFixMipStreaming");
            bool? nativeActive = ReadStatic<bool?>(nativeType, "IsActive");
            bool? appliedOverrides = ReadStatic<bool?>(fixType, "_appliedStreamingOverrides");
            int? activeSceneLoads = ReadStatic<int?>(fixType, "_activeSceneLoads");
            int? quadTreeMode = ReadStatic<int?>(fixType, "_quadTreeWorkerMode");
            bool? hasMapBudgets = ReadStatic<bool?>(fixType, "_hasActiveMapBudgets");
            float? vanillaBudgetMb = ReadStatic<float?>(fixType, "_vanillaBudgetMb");
            int? targetUploadBufMb = ReadStatic<int?>(fixType, "_activeTargetUploadBufferMb");

            int pinnedTotal = ReadStaticCollectionCount(fixType, "PinnedTextures");
            int pinned1p = ReadStaticCollectionCount(fixType, "CurrentFirstPersonTexIds");
            int trackedPreviews = ReadStaticCollectionCount(fixType, "TrackedWeaponPreviewControllers");

            bool? failed = null;
            if (gateType != null && settingsType != null)
            {
                object fixEntry = settingsType.GetField("FixMipStreaming", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                MethodInfo isFailedMi = gateType.GetMethod("IsFailed", BindingFlags.Public | BindingFlags.Static);
                if (fixEntry != null && isFailedMi != null)
                {
                    failed = (bool)isFailedMi.Invoke(null, new[] { fixEntry });
                }
            }

            if (failed == true)
                anomalies.Add("ENGINEFIXES_MIPSTREAMING_FAILED");
            if (streamingActive && gateOn == true && nativeActive != true)
                anomalies.Add("NATIVE_DISTSQ_PATCH_INACTIVE");
            int maxExpectedBufMb = (streamingActive && gateOn == true && targetUploadBufMb.HasValue && targetUploadBufMb.Value > 64)
                ? targetUploadBufMb.Value
                : 64;
            if (uploadBufMb > maxExpectedBufMb && (activeSceneLoads ?? 0) == 0)
                anomalies.Add($"UPLOAD_BUFFER_LEAKED:{uploadBufMb}MB");

            return new
            {
                loaded = true,
                version = info.Metadata?.Version?.ToString(),
                gate_fix_mip_streaming = gateOn,
                failed,
                native_distsq_active = nativeActive,
                applied_overrides = appliedOverrides,
                active_scene_loads = activeSceneLoads,
                quadtree_worker_mode = quadTreeMode,
                has_active_map_budgets = hasMapBudgets,
                vanilla_budget_mb = vanillaBudgetMb.HasValue ? Math.Round(vanillaBudgetMb.Value, 2) : (double?)null,
                target_upload_buffer_mb = targetUploadBufMb,
                pinned_textures_count = pinnedTotal,
                pinned_1p_count = pinned1p,
                tracked_preview_cameras = trackedPreviews
            };
        }
        catch (Exception ex)
        {
            return new { loaded = true, error = ex.Message };
        }
    }

    private static List<object> InspectCameras(bool streamingActive, List<string> anomalies)
    {
        var list = new List<object>();
        Camera[] allCams = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        SSAA mainSsaa = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance._sSAA : null;
        Camera opticCam = CameraManager.Exist && CameraManager.Instance?.OpticCameraManager != null
            ? CameraManager.Instance.OpticCameraManager.Camera
            : null;

        for (int i = 0; i < allCams.Length; i++)
        {
            Camera cam = allCams[i];
            if (cam == null) continue;

            StreamingController sc = cam.GetComponent<StreamingController>();
            SSAA ssaa = cam.GetComponent<SSAA>();
            if (ssaa == null && CameraManager.Exist && CameraManager.Instance != null && ReferenceEquals(cam, CameraManager.Instance.Camera))
            {
                ssaa = mainSsaa;
            }

            bool upscaler = false;
            float ssRatio = 1f;
            int inputW = 0;
            int outputW = 0;
            if (ssaa != null)
            {
                upscaler = ssaa.UsesDLSSUpscaler()
                    || ssaa.UsesFSRUpscaler()
                    || ssaa.UsesFSR2Upscaler()
                    || ssaa.UsesFSR3Upscaler();
                ssRatio = ssaa.GetCurrentSSRatio();
                inputW = ssaa.GetInputWidth();
                outputW = ssaa.GetOutputWidth();
            }

            if (streamingActive && sc != null && ReferenceEquals(cam, opticCam) && sc.streamingMipmapBias < -0.5f)
            {
                anomalies.Add($"OPTIC_CAMERA_OVERBIASED:{sc.streamingMipmapBias:F2}");
            }

            list.Add(new
            {
                name = cam.name,
                active = cam.gameObject.activeInHierarchy,
                enabled = cam.enabled,
                has_streaming_controller = sc != null,
                streaming_bias = sc != null ? Math.Round(sc.streamingMipmapBias, 3) : (double?)null,
                ssaa_upscaler = ssaa != null ? upscaler : (bool?)null,
                ssaa_ratio = ssaa != null ? Math.Round(ssRatio, 4) : (double?)null,
                input_w = ssaa != null ? inputW : (int?)null,
                output_w = ssaa != null ? outputW : (int?)null
            });
        }

        return list;
    }

    private static object InspectFirstPersonTextures(bool streamingActive, bool includeAll, List<string> anomalies)
    {
        GameWorld world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        Player player = world != null ? world.MainPlayer : null;
        if (player == null)
        {
            return new { player_present = false };
        }

        GameObject handsRoot = player.HandsController != null ? player.HandsController.ControllerGameObject : null;
        PlayerBody body = player.PlayerBody;

        var seenIds = new HashSet<int>();
        var allEntries = new List<object>();
        var blurredEntries = new List<object>();
        int totalCount = 0;
        int streamingCount = 0;
        int nonStreamingCount = 0;
        int atMip0Count = 0;
        int blurredCount = 0;

        void ScanRoot(GameObject root, string sourceLabel)
        {
            if (root == null) return;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            var mats = new List<Material>(8);
            var propIds = new List<int>(16);

            for (int r = 0; r < renderers.Length; r++)
            {
                Renderer rend = renderers[r];
                if (rend == null) continue;
                mats.Clear();
                rend.GetSharedMaterials(mats);

                for (int m = 0; m < mats.Count; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;
                    propIds.Clear();
                    mat.GetTexturePropertyNameIDs(propIds);

                    for (int p = 0; p < propIds.Count; p++)
                    {
                        Texture raw = mat.GetTexture(propIds[p]);
                        if (raw == null || raw.dimension != TextureDimension.Tex2D || raw is not Texture2D tex)
                            continue;

                        int id = tex.GetInstanceID();
                        if (!seenIds.Add(id))
                            continue;

                        totalCount++;
                        bool isStream = tex.streamingMipmaps && tex.mipmapCount > 1;
                        if (isStream) streamingCount++;
                        else nonStreamingCount++;

                        int loaded = isStream ? tex.loadedMipmapLevel : 0;
                        int desired = isStream ? tex.desiredMipmapLevel : 0;
                        int requested = isStream ? tex.requestedMipmapLevel : -1;
                        int minMip = isStream ? tex.minimumMipmapLevel : 0;
                        bool loadAll = isStream && ReadLoadAllMips(tex);

                        bool blurred = streamingActive && isStream && loaded > 0;
                        if (isStream && loaded == 0) atMip0Count++;
                        if (blurred) blurredCount++;

                        if (blurred || includeAll)
                        {
                            var entry = new
                            {
                                source = sourceLabel,
                                renderer = rend.name,
                                renderer_active = rend.gameObject.activeInHierarchy && rend.enabled,
                                name = tex.name,
                                width = tex.width,
                                height = tex.height,
                                mip_count = tex.mipmapCount,
                                streaming = isStream,
                                loaded_mip = loaded,
                                desired_mip = desired,
                                requested_mip = requested,
                                min_mip = minMip,
                                load_all_mips = loadAll
                            };
                            if (blurred) blurredEntries.Add(entry);
                            if (includeAll) allEntries.Add(entry);
                        }
                    }
                }
            }
        }

        ScanRoot(handsRoot, "hands_controller");
        if (body != null)
        {
            if (body.BodySkins != null && body.BodySkins.TryGetValue(EBodyModelPart.Hands, out LoddedSkin handsSkin) && handsSkin != null)
            {
                ScanRoot(handsSkin.gameObject, "body_hands");
            }
            if (body._watches != null)
            {
                ScanRoot(body._watches.gameObject, "watches");
            }
        }

        if (blurredCount > 0)
        {
            anomalies.Add($"FIRST_PERSON_WEAPON_BLURRED:{blurredCount}");
        }

        return new
        {
            player_present = true,
            hands_root = handsRoot != null ? handsRoot.name : null,
            total_textures = totalCount,
            streaming_count = streamingCount,
            non_streaming_count = nonStreamingCount,
            at_mip0_count = atMip0Count,
            blurred_count = blurredCount,
            blurred_textures = blurredEntries,
            all_textures = includeAll ? allEntries : null
        };
    }

    private struct DegradedTexInfo
    {
        public string Name;
        public int Width;
        public int Height;
        public int MipCount;
        public int LoadedMip;
        public int DesiredMip;
        public int RequestedMip;
        public int MinMip;
        public bool LoadAllMips;
        public long Score;
    }

    private struct LargeTexInfo
    {
        public string Name;
        public int Width;
        public int Height;
        public string Format;
        public int MipCount;
        public bool IsReadable;
        public long EstGpuBytes;
    }

    private static double GetBitsPerPixel(TextureFormat format)
    {
        return format switch
        {
            TextureFormat.DXT1 or TextureFormat.DXT1Crunched or TextureFormat.BC4 or TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED => 4.0,
            TextureFormat.DXT5 or TextureFormat.DXT5Crunched or TextureFormat.BC5 or TextureFormat.BC6H or TextureFormat.BC7
                or TextureFormat.Alpha8 or TextureFormat.R8 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED => 8.0,
            TextureFormat.RGB565 or TextureFormat.ARGB4444 or TextureFormat.RGBA4444 or TextureFormat.R16
                or TextureFormat.RHalf or TextureFormat.RG16 => 16.0,
            TextureFormat.RGB24 => 24.0,
            TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 or TextureFormat.RFloat
                or TextureFormat.RGHalf or TextureFormat.RG32 or TextureFormat.RGB9e5Float => 32.0,
            TextureFormat.RGBAHalf or TextureFormat.RGFloat or TextureFormat.RGBA64 => 64.0,
            TextureFormat.RGBAFloat => 128.0,
            _ => 8.0
        };
    }

    private static double GetRenderTextureColorBytesPerPixel(RenderTextureFormat format)
    {
        return format switch
        {
            RenderTextureFormat.R8 => 1.0,
            RenderTextureFormat.RGB565 or RenderTextureFormat.ARGB4444 or RenderTextureFormat.ARGB1555
                or RenderTextureFormat.RHalf or RenderTextureFormat.RInt or RenderTextureFormat.RG16 => 2.0,
            RenderTextureFormat.ARGB32 or RenderTextureFormat.BGRA32 or RenderTextureFormat.Default
                or RenderTextureFormat.RGB111110Float or RenderTextureFormat.ARGB2101010
                or RenderTextureFormat.RFloat or RenderTextureFormat.RGHalf or RenderTextureFormat.Depth
                or RenderTextureFormat.Shadowmap => 4.0,
            RenderTextureFormat.ARGBHalf or RenderTextureFormat.DefaultHDR or RenderTextureFormat.RGFloat => 8.0,
            RenderTextureFormat.ARGBFloat => 16.0,
            _ => 4.0
        };
    }

    private static long Estimate2DMipChainBytes(int width, int height, TextureFormat format, int mipCount, int startMip = 0)
    {
        if (width <= 0 || height <= 0) return 0;
        double bpp = GetBitsPerPixel(format);
        int levels = Math.Max(1, mipCount);
        int s = Math.Clamp(startMip, 0, levels - 1);
        long total = 0;
        for (int m = s; m < levels; m++)
        {
            int w = Math.Max(1, width >> m);
            int h = Math.Max(1, height >> m);
            if (bpp <= 8.0 && (format == TextureFormat.DXT1 || format == TextureFormat.DXT5
                || format == TextureFormat.BC4 || format == TextureFormat.BC5
                || format == TextureFormat.BC6H || format == TextureFormat.BC7))
            {
                int bw = (w + 3) / 4;
                int bh = (h + 3) / 4;
                int blockBytes = (int)(bpp * 2.0); // 4 bpp -> 8 B/block, 8 bpp -> 16 B/block
                total += (long)bw * bh * blockBytes;
            }
            else
            {
                total += (long)Math.Ceiling(w * (double)h * bpp / 8.0);
            }
        }
        return total;
    }

    private static object InspectWorldTextures(int topN, out double estimatedTotalGpuMb)
    {
        Texture2D[] allTex = Resources.FindObjectsOfTypeAll<Texture2D>();
        int total2d = 0;
        int streaming2d = 0;
        int nonStreaming2d = 0;
        int degradedCount = 0;
        int pinnedLoadAllCount = 0;
        long streamingLoadedEstBytes = 0;
        long streamingFullEstBytes = 0;
        long nonStreamingEstBytes = 0;

        var degraded = new List<DegradedTexInfo>(64);
        var largeNonStream = new List<LargeTexInfo>(64);

        for (int i = 0; i < allTex.Length; i++)
        {
            Texture2D tex = allTex[i];
            if (tex == null) continue;

            total2d++;
            int w = tex.width;
            int h = tex.height;
            int mips = tex.mipmapCount;
            TextureFormat fmt = tex.format;

            if (tex.streamingMipmaps && mips > 1)
            {
                streaming2d++;
                bool loadAll = ReadLoadAllMips(tex);
                if (loadAll) pinnedLoadAllCount++;

                int loaded = tex.loadedMipmapLevel;
                int desired = tex.desiredMipmapLevel;
                streamingFullEstBytes += Estimate2DMipChainBytes(w, h, fmt, mips, 0);
                streamingLoadedEstBytes += Estimate2DMipChainBytes(w, h, fmt, mips, Math.Max(0, loaded));

                if (loaded > desired)
                {
                    degradedCount++;
                    long score = (long)w * h * (loaded - desired);
                    degraded.Add(new DegradedTexInfo
                    {
                        Name = tex.name,
                        Width = w,
                        Height = h,
                        MipCount = mips,
                        LoadedMip = loaded,
                        DesiredMip = desired,
                        RequestedMip = tex.requestedMipmapLevel,
                        MinMip = tex.minimumMipmapLevel,
                        LoadAllMips = loadAll,
                        Score = score
                    });
                }
            }
            else
            {
                nonStreaming2d++;
                long estBytes = Estimate2DMipChainBytes(w, h, fmt, mips, 0);
                nonStreamingEstBytes += estBytes;

                if (w >= 512 || h >= 512)
                {
                    largeNonStream.Add(new LargeTexInfo
                    {
                        Name = tex.name,
                        Width = w,
                        Height = h,
                        Format = fmt.ToString(),
                        MipCount = mips,
                        IsReadable = tex.isReadable,
                        EstGpuBytes = estBytes
                    });
                }
            }
        }

        // Breakdown of non-Texture2D GPU resources included in Texture.nonStreamingTextureMemory
        Texture2DArray[] arrays = Resources.FindObjectsOfTypeAll<Texture2DArray>();
        long arrayEstBytes = 0;
        for (int i = 0; i < arrays.Length; i++)
        {
            Texture2DArray a = arrays[i];
            if (a == null) continue;
            arrayEstBytes += Estimate2DMipChainBytes(a.width, a.height, a.format, a.mipmapCount, 0) * Math.Max(1, a.depth);
        }

        Cubemap[] cubes = Resources.FindObjectsOfTypeAll<Cubemap>();
        long cubeEstBytes = 0;
        for (int i = 0; i < cubes.Length; i++)
        {
            Cubemap c = cubes[i];
            if (c == null) continue;
            cubeEstBytes += Estimate2DMipChainBytes(c.width, c.height, c.format, c.mipmapCount, 0) * 6L;
        }

        Texture3D[] tex3ds = Resources.FindObjectsOfTypeAll<Texture3D>();
        long tex3dEstBytes = 0;
        for (int i = 0; i < tex3ds.Length; i++)
        {
            Texture3D t3 = tex3ds[i];
            if (t3 == null) continue;
            double bpp = GetBitsPerPixel(t3.format);
            long baseBytes = (long)Math.Ceiling((double)t3.width * t3.height * Math.Max(1, t3.depth) * bpp / 8.0);
            tex3dEstBytes += t3.mipmapCount > 1 ? (long)(baseBytes * 1.143) : baseBytes;
        }

        RenderTexture[] rts = RenderShadowsDomain.SharedRenderTexturesForBundle
            ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
        long rtEstBytes = 0;
        int createdRtCount = 0;
        for (int i = 0; i < rts.Length; i++)
        {
            RenderTexture rt = rts[i];
            if (rt == null || !rt.IsCreated()) continue;
            createdRtCount++;
            double colorBpp = GetRenderTextureColorBytesPerPixel(rt.format);
            double depthBpp = rt.depth > 0 ? Math.Ceiling(rt.depth / 8.0) : 0.0;
            int aa = Math.Max(1, rt.antiAliasing);
            int slices = Math.Max(1, rt.volumeDepth);
            if (rt.dimension == TextureDimension.Cube) slices *= 6;
            double bytes = (double)rt.width * rt.height * slices * (colorBpp + depthBpp) * aa;
            if (rt.useMipMap) bytes *= 1.333;
            rtEstBytes += (long)bytes;
        }

        degraded.Sort((a, b) => b.Score.CompareTo(a.Score));
        largeNonStream.Sort((a, b) => b.EstGpuBytes.CompareTo(a.EstGpuBytes));

        var topDegraded = degraded.Take(topN).Select(x => new
        {
            name = x.Name,
            width = x.Width,
            height = x.Height,
            mip_count = x.MipCount,
            loaded_mip = x.LoadedMip,
            desired_mip = x.DesiredMip,
            requested_mip = x.RequestedMip,
            min_mip = x.MinMip,
            load_all_mips = x.LoadAllMips
        }).ToList();

        var topNonStreaming = largeNonStream.Take(topN).Select(x => new
        {
            name = x.Name,
            width = x.Width,
            height = x.Height,
            format = x.Format,
            mip_count = x.MipCount,
            is_readable = x.IsReadable,
            est_gpu_mb = Math.Round(x.EstGpuBytes / BytesPerMb, 2)
        }).ToList();

        estimatedTotalGpuMb = Math.Round(
            (streamingLoadedEstBytes + nonStreamingEstBytes + arrayEstBytes + cubeEstBytes + tex3dEstBytes + rtEstBytes) / BytesPerMb,
            2);

        return new
        {
            total_2d = total2d,
            streaming_2d = streaming2d,
            non_streaming_2d = nonStreaming2d,
            streaming_loaded_est_mb = Math.Round(streamingLoadedEstBytes / BytesPerMb, 2),
            streaming_full_mip0_est_mb = Math.Round(streamingFullEstBytes / BytesPerMb, 2),
            non_streaming_2d_est_mb = Math.Round(nonStreamingEstBytes / BytesPerMb, 2),
            tex2d_array_count = arrays.Length,
            tex2d_array_est_mb = Math.Round(arrayEstBytes / BytesPerMb, 2),
            cubemap_count = cubes.Length,
            cubemap_est_mb = Math.Round(cubeEstBytes / BytesPerMb, 2),
            tex3d_count = tex3ds.Length,
            tex3d_est_mb = Math.Round(tex3dEstBytes / BytesPerMb, 2),
            render_texture_created_count = createdRtCount,
            render_texture_est_mb = Math.Round(rtEstBytes / BytesPerMb, 2),
            degraded_streaming_count = degradedCount,
            pinned_load_all_mips_count = pinnedLoadAllCount,
            top_degraded = topDegraded,
            top_non_streaming_512plus = topNonStreaming
        };
    }

    private static object InspectTextureQuadTrees(bool streamingActive, List<string> anomalies)
    {
        int treeCount = 0;
        int invalidBoundsCount = 0;
        int explicitRequestCount = 0;
        int clearedRequestCount = 0;

        try
        {
            if (TextureQuadTree._treesLock != null && TextureQuadTree._trees != null)
            {
                lock (TextureQuadTree._treesLock)
                {
                    treeCount = TextureQuadTree._trees.Count;
                    foreach (TextureQuadTree tree in TextureQuadTree._trees)
                    {
                        if (tree == null) continue;
                        if (tree.Bounds.width <= 0f || tree.Bounds.height <= 0f)
                            invalidBoundsCount++;
                        if (tree._texture != null)
                        {
                            if (tree._texture.requestedMipmapLevel >= 0)
                                explicitRequestCount++;
                            else
                                clearedRequestCount++;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        if (invalidBoundsCount > 0)
            anomalies.Add($"QUADTREE_INVALID_BOUNDS:{invalidBoundsCount}");

        bool workerAlive = TextureQuadTree._workThreads != null && TextureQuadTree._workThreads.IsAlive;
        bool ctsCancelled = TextureQuadTree._terminateToken.IsCancellationRequested;
        if (streamingActive && treeCount > 0 && !workerAlive)
            anomalies.Add("QUADTREE_WORKER_DEAD");

        return new
        {
            tree_count = treeCount,
            worker_alive = workerAlive,
            cts_cancelled = ctsCancelled,
            invalid_bounds_count = invalidBoundsCount,
            explicit_request_count = explicitRequestCount,
            cleared_request_count = clearedRequestCount
        };
    }

    private static T ReadStatic<T>(Type type, string memberName)
    {
        if (type == null) return default;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        try
        {
            PropertyInfo pi = type.GetProperty(memberName, flags);
            if (pi != null)
            {
                object v = pi.GetValue(null);
                return v != null ? (T)v : default;
            }
            FieldInfo fi = type.GetField(memberName, flags);
            if (fi != null)
            {
                object v = fi.GetValue(null);
                return v != null ? (T)v : default;
            }
        }
        catch
        {
        }
        return default;
    }

    private static int ReadStaticCollectionCount(Type type, string fieldName)
    {
        if (type == null) return -1;
        try
        {
            FieldInfo fi = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object col = fi?.GetValue(null);
            if (col == null) return -1;
            PropertyInfo countPi = col.GetType().GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
            if (countPi != null)
                return (int)countPi.GetValue(col);
        }
        catch
        {
        }
        return -1;
    }
}
