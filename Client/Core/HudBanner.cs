using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace OdtTelemetry.Core;

internal static class HudBanner
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, string> PersistentBySource = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] SourcePriority = { "bench", "probe", "capture", "default" };
    private static GUIContent _cachedContent;

    private static string _flashText;
    private static long _flashUntilQpc;
    private static int _stateVersion;

    private static int _cachedVersion = -1;
    private static bool _cachedFlashActive;
    private static string _cachedLine;

    private static GUIStyle _boxStyle;
    private static GUIStyle _labelStyle;

    internal static void SetPersistent(string text)
        => SetPersistent("default", text);

    internal static void SetPersistent(string source, string text)
    {
        string key = string.IsNullOrWhiteSpace(source) ? "default" : source.Trim();
        lock (Sync)
        {
            if (string.IsNullOrEmpty(text))
            {
                if (PersistentBySource.Remove(key))
                {
                    _stateVersion++;
                }
            }
            else if (!PersistentBySource.TryGetValue(key, out string existing) ||
                     !string.Equals(existing, text, StringComparison.Ordinal))
            {
                PersistentBySource[key] = text;
                _stateVersion++;
            }
        }
    }

    internal static void Flash(string text, float durationSec = 3.0f)
    {
        long now = QpcClock.Now();
        float clampedSec = (float.IsNaN(durationSec) || float.IsInfinity(durationSec) || durationSec < 0f)
            ? 0f
            : durationSec;
        long until = now + (long)(clampedSec * QpcClock.Frequency);
        lock (Sync)
        {
            _flashText = string.IsNullOrEmpty(text) ? null : text;
            _flashUntilQpc = until;
            _stateVersion++;
        }
    }

    internal static bool ShouldRenderHost(bool enabled)
    {
        if (!enabled) return false;
        long now = QpcClock.Now();
        lock (Sync)
        {
            if (!string.IsNullOrEmpty(_flashText))
            {
                if (now <= _flashUntilQpc) return true;
                _flashText = null;
                _stateVersion++;
            }
            return PersistentBySource.Count > 0;
        }
    }

    internal static void DrawIfActive(bool enabled)
    {
        if (!enabled) return;
        var ev = Event.current;
        if (ev == null || ev.type != EventType.Repaint) return;

        long now = QpcClock.Now();
        string line;
        bool contentUpdated = false;
        lock (Sync)
        {
            bool hasFlash = !string.IsNullOrEmpty(_flashText) && now <= _flashUntilQpc;
            if (!hasFlash && _flashText != null)
            {
                _flashText = null;
            }

            if (_cachedVersion != _stateVersion || _cachedFlashActive != hasFlash)
            {
                string persistent = ResolvePersistentLocked();
                bool hasPersistent = !string.IsNullOrEmpty(persistent);
                if (!hasPersistent && !hasFlash)
                {
                    _cachedLine = null;
                }
                else if (hasPersistent && hasFlash)
                {
                    _cachedLine = $"[ODT-Telem] {persistent}  |  {_flashText}";
                }
                else if (hasPersistent)
                {
                    _cachedLine = $"[ODT-Telem] {persistent}";
                }
                else
                {
                    _cachedLine = $"[ODT-Telem] {_flashText}";
                }
                _cachedVersion = _stateVersion;
                _cachedFlashActive = hasFlash;
                contentUpdated = true;
            }

            line = _cachedLine;
        }

        if (string.IsNullOrEmpty(line)) return;
        _cachedContent ??= new GUIContent();
        if (contentUpdated)
        {
            _cachedContent.text = line;
        }

        if (_boxStyle == null)
        {
            _boxStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(10, 10, 5, 5)
            };
            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                richText = false,
                wordWrap = false
            };
            _labelStyle.normal.textColor = new Color(0.92f, 0.98f, 0.72f, 1f);
        }

        float maxWidth = Mathf.Max(220f, Screen.width - 32f);
        float width = Mathf.Clamp(line.Length * 7.8f + 24f, 220f, maxWidth);
        var rect = new Rect(14f, 14f, width, 28f);
        GUI.Box(rect, GUIContent.none, _boxStyle);
        GUI.Label(new Rect(rect.x + 8f, rect.y + 3f, rect.width - 16f, 22f), _cachedContent, _labelStyle);
    }

    private static string ResolvePersistentLocked()
    {
        for (int i = 0; i < SourcePriority.Length; i++)
        {
            if (PersistentBySource.TryGetValue(SourcePriority[i], out string val) &&
                !string.IsNullOrEmpty(val))
            {
                return val;
            }
        }
        foreach (var kv in PersistentBySource)
        {
            if (!string.IsNullOrEmpty(kv.Value)) return kv.Value;
        }
        return null;
    }
}

// Dedicated IMGUI host enabled only while a persistent banner or flash message is active,
// ensuring zero OnGUI overhead per frame when idle.
internal sealed class HudBannerHost : MonoBehaviour
{
    public HudBannerHost(IntPtr pointer) : base(pointer) { }

    private void Awake()
    {
        useGUILayout = false;
    }

    private void OnGUI()
    {
        HudBanner.DrawIfActive(Config.TelemetryConfig.ShowHudBanner == null || Config.TelemetryConfig.ShowHudBanner.Value);
    }
}
