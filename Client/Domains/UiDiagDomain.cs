using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.UI;

namespace OdtTelemetry.Domains;

/// <summary>
/// Passive on-demand Unity UI Canvas census ("ui") for SPT 5.0 IL2CPP.
/// Enumerates active root Canvas components with plugin ownership attribution and
/// best-effort Canvas.willRenderCanvases subscriber count. Zero per-frame cost, zero Harmony hooks.
/// </summary>
internal sealed class UiDiagDomain : ITelemetryDomain
{
    public string Name => "ui";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("ui", SnapshotUi);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // Purely passive on-demand snapshot; zero per-frame or 2 Hz cost.
    }

    public void OnShutdown()
    {
    }

    private static object SnapshotUi(Dictionary<string, string> query)
    {
        var allCanvases = UnityEngine.Object.FindObjectsByType<Canvas>(
            FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);

        var rootRows = new List<(int Graphics, object Row)>();
        int totalCanvases = 0;
        int rootCount = 0;
        int pluginCanvasCount = 0;
        int totalGraphics = 0;

        for (int i = 0; i < allCanvases.Length; i++)
        {
            Canvas c = allCanvases[i];
            if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
            totalCanvases++;
            if (!c.isRootCanvas) continue;
            rootCount++;

            string ownerGuid = null;
            string ownerAsm = null;
            bool hasGameScript = false;
            try
            {
                var behaviours = c.GetComponents<MonoBehaviour>();
                if (behaviours != null)
                {
                    for (int b = 0; b < behaviours.Length; b++)
                    {
                        var mb = behaviours[b];
                        if (mb == null) continue;
                        var owner = ModOwnership.ResolveType(mb.GetType());
                        if (string.Equals(owner.Category, "game", StringComparison.Ordinal))
                        {
                            hasGameScript = true;
                            break;
                        }
                        if (ownerGuid == null && owner.IsPlugin)
                        {
                            ownerGuid = owner.ModGuid;
                            ownerAsm = owner.AssemblyName;
                        }
                    }
                }
            }
            catch { }

            if (hasGameScript)
            {
                ownerGuid = null;
                ownerAsm = null;
            }
            else if (ownerGuid != null)
            {
                pluginCanvasCount++;
            }

            int graphicsCount = 0;
            try
            {
                var gs = c.GetComponentsInChildren<Graphic>(false);
                graphicsCount = gs != null ? gs.Length : 0;
            }
            catch { }
            totalGraphics += graphicsCount;

            rootRows.Add((graphicsCount, new
            {
                name = c.name,
                path = CoreDomain.GetTransformPath(c.transform),
                render_mode = c.renderMode.ToString(),
                sorting_order = c.sortingOrder,
                override_sorting = c.overrideSorting,
                pixel_perfect = c.pixelPerfect,
                scale_factor = Math.Round(c.scaleFactor, 3),
                child_graphics_count = graphicsCount,
                owner_mod_guid = ownerGuid,
                owner_assembly = ownerAsm
            }));
        }

        int? willRenderSubscribers = TryReadWillRenderCanvasesSubscribers();
        rootRows.Sort((a, b) => b.Graphics.CompareTo(a.Graphics));

        return new
        {
            passive_mode = true,
            total_active_canvases = totalCanvases,
            root_canvas_count = rootCount,
            plugin_owned_root_canvases = pluginCanvasCount,
            total_active_graphics = totalGraphics,
            will_render_canvases_subscribers = willRenderSubscribers,
            root_canvases = rootRows.Select(x => x.Row).ToArray()
        };
    }

    private static int? TryReadWillRenderCanvasesSubscribers()
    {
        try
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            object raw = typeof(Canvas).GetProperty("willRenderCanvasesField", flags)?.GetValue(null)
                ?? typeof(Canvas).GetProperty("willRenderCanvases", flags)?.GetValue(null);
            if (raw == null) return 0;

            if (raw is Delegate del) return del.GetInvocationList().Length;

            // IL2CPP delegate wrapper: check GetInvocationList() via reflection if exposed
            MethodInfo getList = raw.GetType().GetMethod("GetInvocationList", BindingFlags.Instance | BindingFlags.Public);
            if (getList != null)
            {
                object listObj = getList.Invoke(raw, null);
                if (listObj is Array arr) return arr.Length;
                var lenProp = listObj?.GetType().GetProperty("Length") ?? listObj?.GetType().GetProperty("Count");
                if (lenProp != null && lenProp.GetValue(listObj) is int n) return n;
            }
        }
        catch { }
        return null;
    }
}
