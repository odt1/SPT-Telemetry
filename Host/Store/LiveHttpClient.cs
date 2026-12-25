using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using OdtTelemetry.Host.Commands;

namespace OdtTelemetry.Host.Store;

internal sealed class LiveHttpClient : IDisposable
{
    internal static int? DefaultPortOverride;
    private readonly HttpClient _http;
    public string BaseUrl { get; }

    public LiveHttpClient(string host = null, int? port = null, double timeoutSec = 10.0)
    {
        string effHost = !string.IsNullOrWhiteSpace(host)
            ? host
            : (Environment.GetEnvironmentVariable("TELEM_HOST") ?? HostPaths.DefaultHost);
        int effPort = port ?? DefaultPortOverride ?? ResolveEnvPort() ?? HostPaths.DefaultPort;
        BaseUrl = $"http://{effHost}:{effPort}";
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
    }

    private static int? ResolveEnvPort()
    {
        string raw = Environment.GetEnvironmentVariable("TELEM_PORT");
        return int.TryParse(raw, out int p) && p is >= 1 and <= 65535 ? p : null;
    }

    public string GetRaw(string path)
    {
        using var resp = _http.GetAsync(BaseUrl + path).GetAwaiter().GetResult();
        string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} from GET {path}: {body}");
        return body;
    }

    public JsonDocument GetJson(string path) => JsonDocument.Parse(GetRaw(path));

    public string PostJsonRaw(string path, string jsonBody)
    {
        using var content = new StringContent(jsonBody ?? "{}", Encoding.UTF8, "application/json");
        using var resp = _http.PostAsync(BaseUrl + path, content).GetAwaiter().GetResult();
        string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} from POST {path}: {body}");
        return body;
    }

    /// <summary>
    /// LoopbackServer wraps all HTTP JSON responses in {"ok":true,"qpc_ticks":...,"data":{...},"error":null}.
    /// Unwraps the inner data object when present, or returns root unchanged.
    /// </summary>
    public static JsonElement UnwrapData(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out _)
            && root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object)
            return data;
        return root;
    }

    public bool TryCheckHealth(out bool remoteControlEnabled, out string version)
    {
        remoteControlEnabled = false;
        version = string.Empty;
        try
        {
            string raw = GetRaw("/status");
            using var doc = JsonDocument.Parse(raw);
            var r = UnwrapData(doc.RootElement);
            if (r.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                version = v.GetString() ?? string.Empty;
            if (r.TryGetProperty("control_plane", out var cp) && cp.ValueKind == JsonValueKind.Object &&
                cp.TryGetProperty("remote_control_enabled", out var rc) && rc.ValueKind == JsonValueKind.True)
                remoteControlEnabled = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads current in_raid, screen name, and headless flag from /status for preflight bench guards.
    /// </summary>
    public bool TryGetScreenState(out bool inRaid, out string screen, out bool isHeadless)
    {
        inRaid = false;
        screen = string.Empty;
        isHeadless = false;
        try
        {
            string raw = GetRaw("/status");
            using var doc = JsonDocument.Parse(raw);
            var r = UnwrapData(doc.RootElement);
            if (r.TryGetProperty("in_raid", out var ir) && ir.ValueKind == JsonValueKind.True)
                inRaid = true;
            if (r.TryGetProperty("screen", out var sc) && sc.ValueKind == JsonValueKind.String)
                screen = sc.GetString() ?? string.Empty;
            if (r.TryGetProperty("is_headless", out var ih) && ih.ValueKind == JsonValueKind.True)
                isHeadless = true;
            else if (r.TryGetProperty("system", out var sys) && sys.ValueKind == JsonValueKind.Object
                && sys.TryGetProperty("is_headless", out var sih) && sih.ValueKind == JsonValueKind.True)
                isHeadless = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Preflight check warning if EngineFixes 'Disable all fixes (A/B test)' is left ON before a capture/bench.
    /// Avoids invoking a heavy main-thread /snapshot/memory walk unless an EngineFixes contributor is present.
    /// </summary>
    public bool CheckEngineFixesDisabledAllWarning()
    {
        try
        {
            string capsRaw = GetRaw("/capabilities");
            if (capsRaw.IndexOf("enginefixes", StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            // Prefer SPT 5.0 TelemetryBus /snapshot/enginefixes (fast, zero-reflection) when mounted.
            try
            {
                string efRaw = GetRaw("/snapshot/enginefixes");
                using var efDoc = JsonDocument.Parse(efRaw);
                var efRoot = UnwrapData(efDoc.RootElement);
                if (efRoot.ValueKind == JsonValueKind.Object)
                {
                    if ((efRoot.TryGetProperty("master_enabled", out var me) && me.ValueKind == JsonValueKind.False)
                        || (efRoot.TryGetProperty("disabled_all", out var da5) && da5.ValueKind == JsonValueKind.True))
                    {
                        Console.Error.WriteLine("[WARN] EngineFixes optimizations are currently OFF (master_enabled=false / disabled_all=true)!");
                        return true;
                    }
                    return false;
                }
            }
            catch { }

            string raw = GetRaw("/snapshot/memory");
            using var doc = JsonDocument.Parse(raw);
            var r = UnwrapData(doc.RootElement);
            if ((r.TryGetProperty("enginefixes_health", out var ef) || r.TryGetProperty("enginefixes", out ef))
                && ef.ValueKind == JsonValueKind.Object
                && ((ef.TryGetProperty("disabled_all", out var da) && da.ValueKind == JsonValueKind.True)
                    || (ef.TryGetProperty("master_enabled", out var me2) && me2.ValueKind == JsonValueKind.False)))
            {
                Console.Error.WriteLine("[WARN] EngineFixes optimizations are currently OFF (master_enabled=false / disabled_all=true)!");
                return true;
            }
        }
        catch { }
        return false;
    }

    public void Dispose() => _http.Dispose();
}
