using UnityEngine;

namespace OdtTelemetry.Core;

internal static class HudBanner
{
    private static string _persistentStatus;
    private static string _flashText;
    private static float _flashUntil;
    private static GUIStyle _boxStyle;
    private static GUIStyle _labelStyle;

    internal static void SetPersistent(string text)
    {
        _persistentStatus = string.IsNullOrEmpty(text) ? null : text;
    }

    internal static void Flash(string text, float durationSec = 3.0f)
    {
        _flashText = text;
        _flashUntil = Time.realtimeSinceStartup + durationSec;
    }

    internal static void DrawIfActive(bool enabled)
    {
        if (!enabled) return;
        bool hasFlash = !string.IsNullOrEmpty(_flashText) && Time.realtimeSinceStartup <= _flashUntil;
        bool hasPersistent = !string.IsNullOrEmpty(_persistentStatus);
        if (!hasFlash && !hasPersistent) return;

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

        string line = hasPersistent && hasFlash
            ? $"[ODT-Telem] {_persistentStatus}  |  {_flashText}"
            : hasPersistent
                ? $"[ODT-Telem] {_persistentStatus}"
                : $"[ODT-Telem] {_flashText}";

        float width = Mathf.Clamp(line.Length * 7.8f + 24f, 220f, Screen.width - 32f);
        var rect = new Rect(14f, 14f, width, 28f);
        GUI.Box(rect, GUIContent.none, _boxStyle);
        GUI.Label(new Rect(rect.x + 8f, rect.y + 3f, rect.width - 16f, 22f), line, _labelStyle);
    }
}
