using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OdtTelemetry.Core;

internal sealed class ScrubContext
{
    public string UserProfileDir { get; set; }
    public string GameRootDir { get; set; }
    public string ProfileId { get; set; }
    public string ProfileNickname { get; set; }
    public string MachineName { get; set; }
}

// Pure-C# privacy redactor for shareable replay bundles (.zip) and launch arguments.
// Zero Unity dependencies so it can be unit-tested directly by Telemetry.Tests.
internal static class PrivacyScrubber
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex WindowsUserPathRegex = new(
        @"(?:(?<drive>[A-Za-z]:)|(?<uncslash>\\\\\\\\|\\\\)(?<unchost>[^\\/\r\n""'<>|(),;\[\]:*?\s]+))(?<mid>(?:\\\\|\\|/)Users(?:\\\\|\\|/))(?<user>[^\s\\/\r\n""'<>|(),;\[\]:*?]+(?: [^\s\\/\r\n""'<>|(),;\[\]:*?]+){0,2}(?=(?:\\\\|\\|/))|[^\\/\r\n""'<>|(),;\[\]:*?\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex LinuxHomePathRegex = new(
        @"(?<drive>[A-Za-z]:)?(?<mid>(?:\\\\|\\|/)home(?:\\\\|\\|/))(?<user>[^\\/\r\n""'<>|(),;\[\]:*?\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PhpSessIdRegex = new(
        @"(?<prefix>\bPHPSESSID\s*[=:]\s*)(?<val>[A-Za-z0-9._\-]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly JsonSerializerOptions ScrubJsonWriteOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex AuthHeaderQuotedRegex = new(
        @"(?<prefix>(?<![?&])(?:\bAuthorization|\bX-Api-Key|\bApiKey|\bapi_key|\bAccessToken|\baccess_token|\bRefreshToken|\brefresh_token|\bSessionToken|\bsession_token|\bSessionId|\bsession_id|\bAuthToken|\bauth_token|\bPassword|\bPasswd|\bSecret|\bWebhookUrl|\bwebhook_url)[ \t]{0,8}(?:\\?"")?[ \t]{0,8}[:=][ \t]{0,8})(?:(?<open>"")(?<scheme>(?:Bearer|Basic)[ \t]+)?(?<val>(?:\\.|[^""\\\r\n]){4,})(?="")|(?<open>\\"")(?<scheme>(?:Bearer|Basic)[ \t]+)?(?<val>(?:\\\\|[^""\\\r\n]){4,})(?=\\""))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex AuthHeaderRegex = new(
        @"(?<prefix>(?<![?&])(?:\bAuthorization|\bX-Api-Key|\bApiKey|\bapi_key|\bAccessToken|\baccess_token|\bRefreshToken|\brefresh_token|\bSessionToken|\bsession_token|\bSessionId|\bsession_id|\bAuthToken|\bauth_token|\bPassword|\bPasswd|\bSecret|\bWebhookUrl|\bwebhook_url)[ \t]{0,8}""?[ \t]{0,8}[:=][ \t]{0,8}""?(?:(?:Bearer|Basic)[ \t]+)?)(?<val>[A-Za-z0-9._\-+/=:?&#]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JsonCookieHeaderRegex = new(
        @"(?<prefix>""(?:Set-Cookie|Cookie)""\s*:\s*"")(?<val>(?:\\.|[^""\\\r\n])+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex PlainCookieHeaderRegex = new(
        @"(?<prefix>(?:^|(?<=[\r\n\s""]))(?:Set-Cookie|Cookie)\s*:\s*)(?<val>[^\r\n""{}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CliTokenRegex = new(
        @"(?<prefix>(?:-token|--token|-session|--session)[=\s]+""?)(?<val>[^""\\\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex KeyValueTokenRegex = new(
        @"(?<prefix>\bkey\s*:\s*(?:token|session|password|passwd|secret|apikey|api_key|auth)\s+value\s*:\s*""?)(?<val>[^""\\\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JsonBackendUrlRegex = new(
        @"(?<prefix>""?(?:BackendUrl|ServerUrl|HostUrl|RemoteUrl|MatchmakerUrl|WebhookUrl)""?[ \t]{0,8}[:=][ \t]{0,8}""?)(?<url>https?://[^""'\\\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UrlHostRegex = new(
        @"(?<scheme>(?:https?|wss?|udp|tcp)://)(?:(?<userinfo>[^/\\\s""'<>?#)\]}@;]+)@)?(?<host>\[[0-9A-Fa-f:.]+\]|[^/\\\s""'<>:,}?#)\]\[;]+)(?<port>:\d{2,5})?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UrlQuerySecretRegex = new(
        @"(?<prefix>[?&](?:token|api_key|apikey|key|auth|auth_token|access_token|refresh_token|sig|secret|password|session|session_id|session_token)=)(?<val>[^&\\\s""'<>#)\]}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex DiscordWebhookPathRegex = new(
        @"(?<prefix>/api/(?:v\d+/)?webhooks/\d+/)(?<token>[^/\\\s""'<>?#)\]}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex IpWithPortRegex = new(
        @"(?<![\d.])(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?<port>:\d{2,5})\b",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BracketedIpv6WithPortRegex = new(
        @"\[(?<ip>[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){0,3}(?:%[A-Za-z0-9_.\-]+)?)\](?<port>:\d{2,5})?",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ContextIpRegex = new(
        @"(?<prefix>\b(?:(?:ips?|host|endpoint|peer|remote|server|client|address)[ \t]{0,8}""?[ \t]{0,8}[:=][ \t]{0,8}""?|connect(?:ing|ed)?[ \t]+to(?:[ \t]{0,8}[:=][ \t]{0,8}|[ \t]{1,8})""?))(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?![\d.])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ContextIpv6Regex = new(
        @"(?<prefix>\b(?:(?:ips?|host|endpoint|peer|remote|server|client|address)[ \t]{0,8}""?[ \t]{0,8}[:=][ \t]{0,8}""?|connect(?:ing|ed)?[ \t]+to(?:[ \t]{0,8}[:=][ \t]{0,8}|[ \t]{1,8})""?))(?<ip>[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){0,3}(?:%[A-Za-z0-9_.\-]+)?)(?![0-9A-Fa-f:.])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CachedLocalIpsRegex = new(
        @"(?<prefix>\bCached\s+local\s+IPs\s*:\s*)(?<list>[^\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaHostResponseIpsRegex = new(
        @"(?<prefix>\bHostResponse\s+Data\s*:\s*IPs\s*:\s*)(?<list>[^,\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaPingingCheckingRegex = new(
        @"(?<prefix>\bChecking\s+)(?<ip>[^\s,\r\n]+)(?<suffix>\s+which\s+is\s+IPv[46]\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaPingingPickedRegex = new(
        @"(?<prefix>\bPicked\s+candidate\s+)(?<ip>(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}|\[?[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){0,3}(?:%[A-Za-z0-9_.\-]+)?\]?))(?<port>:\d{2,5})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BareIpv4InListRegex = new(
        @"(?<![\d.])(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?![\d.])",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex BareIpv6InListRegex = new(
        @"(?<![0-9A-Fa-f:])(?<ip>[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){0,3}(?:%[A-Za-z0-9_.\-]+)?)(?![0-9A-Fa-f:.])",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaPeerConnRegex = new(
        @"(?<prefix>\bReceived\s+connection\s+from\s+)[0-9a-fA-F]{24}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaQueueingProfileRegex = new(
        @"(?<prefix>\bQueueing\s+profile\s*:\s*)[^,\r\n]+,\s*[0-9a-fA-F]{24}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaPeerConnectedRegex = new(
        @"(?<user>[^\s(\r\n]{1,64}\s+)?(?<prefix>\()[0-9a-fA-F]{24}(?<suffix>\)\s+connected\s+with\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex FikaRaidCodeRegex = new(
        @"(?<prefix>\bRaid\s*Code""?\s*[:=]\s*""?)(?<val>[^\s""',}\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JsonProfileIdRegex = new(
        @"(?<prefix>""(?:profile_id|profileId|aid|account_id|accountId)""\s*:\s*"")(?<val>[A-Za-z0-9_\-]{12,})""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JsonPlayerNameRegex = new(
        @"(?<prefix>""(?:profile_name|nickname|last_aggressor|aggressor)""\s*:\s*"")(?<val>(?:\\.|[^""\\\r\n])+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ProfilePathHexRegex = new(
        @"(?<prefix>user[\\/]+profiles[\\/]+)[0-9a-fA-F]{24}(?<suffix>\.json)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex WsSessionHexRegex = new(
        @"(?<prefix>/ws/session/)[0-9a-fA-F]{24}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex FikaServerProfileIdRegex = new(
        @"(?<prefix>(?:\bSent\s+WS\s+FikaHeadlessStartRaid\s+to\s+|\bCoop\s+session\s+|\bDeleted\s+match\s+\[|\bassets[\\/]+scripts[\\/]+|\bfor\s+headless\s+profile\s+|\blaunch\s+settings\s+for\s+|\[SPTarkov\.Server\.Core\.Services\.Profile\.ProfileMigrationService\]\s+))[0-9a-fA-F]{24}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex FikaDownloadedProfileRegex = new(
        @"\b[0-9a-fA-F]{24}(?<suffix>\s+has\s+downloaded\s+their\s+profile\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex SiblingSptRootRegex = new(
        @"(?:(?<=file:///)|(?<![A-Za-z0-9_\\/]))[A-Za-z]:(?:\\\\|\\|/)[^\r\n""'<>|*?:;,\t]{1,320}?(?<sep>\\\\|\\|/)(?=(?:EscapeFromTarkov(?:_Data|\.exe)|SPT_Runtime|BepInEx)(?:\\\\|\\|/|$|[\s""',;)\]}]))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly HashSet<string> GenericNicknameStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "bot", "scav", "usec", "bear", "pmc", "player", "main", "true", "false", "null", "none",
        "error", "info", "warn", "debug", "test", "user", "admin", "default", "system", "unity",
        "client", "server", "local", "game", "raid", "boss", "sniper", "raider", "rogue"
    };

    private static readonly HashSet<string> GenericMachineStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop", "laptop", "workstation", "computer", "host", "localhost", "windows", "win10",
        "win11", "home", "gaming", "main", "system", "server", "client", "default", "local",
        "admin", "user", "test", "unity", "tarkov"
    };

    private static readonly HashSet<string> SafePublicDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "raw.githubusercontent.com",
        "sp-tarkov.com",
        "hub.sp-tarkov.com",
        "forge.sp-tarkov.com",
        "sp-tushonka.com",
        "nuget.sp-tushonka.com",
        "sp-mod.com",
        "docs.unity3d.com",
        "unity3d.com",
        "microsoft.com",
        "learn.microsoft.com",
        "nuget.org",
        "schema.org",
        "w3.org",
        "json-schema.org"
    };

    private static readonly string[] SensitiveConfigKeyTokens =
    {
        "password",
        "passwd",
        "token",
        "secret",
        "apikey",
        "api_key",
        "webhook",
        "cookie",
        "phpsessid",
        "backendurl",
        "serverurl",
        "hostip",
        "serverip",
        "remoteip",
        "publicip",
        "externalip",
        "forceip",
        "forcebindip",
        "bindip",
        "authkey",
        "authorization",
        "raidcode",
        "sessionid"
    };

    private static readonly HashSet<string> IpContextJsonKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ip", "ips", "host", "hosts", "endpoint", "endpoints", "peer", "peers",
        "remote", "server", "client", "address", "addresses"
    };

    private static bool IsIpContextJsonKey(string propName)
    {
        if (string.IsNullOrWhiteSpace(propName)) return false;
        string trimmed = propName.Trim();
        if (IpContextJsonKeys.Contains(trimmed)) return true;
        return trimmed.EndsWith("_ip", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("_ips", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> NonSensitiveExactKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        // ODT-Telemetry's own UTC+PID capture baseline ID in status.json session_delta (never an auth/EFT session token).
        "baseline_session_id",
        "baselinesessionid"
    };

    private static bool LooksLikeCodeSignatureKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        // Mutator targets like "bepinex:com.author.mod:Net:API Key (optional)" are real config targets, never method signatures.
        if (key.StartsWith("bepinex:", StringComparison.OrdinalIgnoreCase)) return false;
        // Assembly-qualified generic type keys in harmony.json all_targets (e.g. "...Version=0.0.0.0, Culture=neutral, PublicKeyToken=null...").
        if (key.IndexOf(", Version=", StringComparison.Ordinal) >= 0 ||
            key.IndexOf("PublicKeyToken=", StringComparison.Ordinal) >= 0)
            return true;
        // Method signature dictionary keys (e.g. "Assembly-CSharp:EFT.TarkovApplication.LocalGameMatching(..., CancellationToken)").
        int colon = key.IndexOf(':');
        if (colon > 0)
        {
            int dot = key.IndexOf('.', colon + 1);
            if (dot > colon && (key.IndexOf('(', dot) > 0 || key.IndexOf('[', dot) > 0))
                return true;
        }
        return false;
    }

    internal static bool IsSensitiveConfigKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string trimmed = key.Trim();
        if (NonSensitiveExactKeys.Contains(trimmed) || LooksLikeCodeSignatureKey(trimmed))
            return false;
        string normalized = trimmed.Replace(" ", string.Empty).Replace("-", string.Empty).Replace("_", string.Empty);
        if (NonSensitiveExactKeys.Contains(normalized))
            return false;
        for (int i = 0; i < SensitiveConfigKeyTokens.Length; i++)
        {
            if (normalized.IndexOf(SensitiveConfigKeyTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsSensitiveConfigKey(string section, string key)
    {
        if (IsSensitiveConfigKey(key)) return true;
        if (string.IsNullOrWhiteSpace(section)) return false;
        if (IsSensitiveConfigKey(section)) return true;
        return IsSensitiveConfigKey(section + key);
    }

    internal static string ScrubConfigValue(string key, string value)
        => ScrubConfigValue(null, key, value);

    internal static string ScrubConfigValue(string section, string key, string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (IsSensitiveConfigKey(section, key))
        {
            if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
            if (IsCleanLoopbackConfigValue(value))
            {
                return value;
            }
            return "<REDACTED>";
        }
        return ScrubText(value, null);
    }

    internal static string[] ScrubCommandLineArgs(string[] rawArgs, ScrubContext ctx = null)
    {
        if (rawArgs == null || rawArgs.Length == 0) return Array.Empty<string>();
        var result = new string[rawArgs.Length];
        bool redactNextValue = false;

        for (int i = 0; i < rawArgs.Length; i++)
        {
            string arg = rawArgs[i] ?? string.Empty;
            if (redactNextValue)
            {
                result[i] = "<REDACTED>";
                redactNextValue = false;
                continue;
            }

            if (string.Equals(arg, "-token", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "--token", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-session", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "--session", StringComparison.OrdinalIgnoreCase))
            {
                result[i] = arg;
                redactNextValue = true;
                continue;
            }

            if (arg.StartsWith("-token=", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--token=", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("-session=", StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith("--session=", StringComparison.OrdinalIgnoreCase))
            {
                int eq = arg.IndexOf('=');
                result[i] = arg.Substring(0, eq + 1) + "<REDACTED>";
                continue;
            }

            // Arg 0 is the executable path: keep filename, scrub directory.
            if (i == 0)
            {
                result[i] = ScrubText(arg, ctx);
                continue;
            }

            result[i] = ScrubText(arg, ctx);
        }

        return result;
    }

    internal static string ScrubText(string text, ScrubContext ctx, bool isJson = false)
    {
        if (string.IsNullOrEmpty(text)) return text;

        if (isJson)
        {
            if (TryScrubJsonDocument(text, ctx, out string scrubbedJson))
                return scrubbedJson;
            if (text.IndexOf('\n') >= 0 && TryScrubJsonLines(text, ctx, out string scrubbedJsonl))
                return scrubbedJsonl;
        }

        return ScrubPlainText(text, ctx, isJson);
    }

    private static bool TryScrubJsonDocument(string text, ScrubContext ctx, out string result)
    {
        result = null;
        try
        {
            string clean = text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;
            var node = JsonNode.Parse(clean, null, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (node == null) return false;
            var scrubbed = ScrubJsonNodeRecursive(node, null, ctx);
            result = scrubbed == null ? "null" : scrubbed.ToJsonString(ScrubJsonWriteOptions);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryScrubJsonLines(string text, ScrubContext ctx, out string result)
    {
        result = null;
        string[] lines = text.Split('\n');
        int jsonLineCount = 0;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            string rawLine = lines[i];
            bool hadCr = rawLine.EndsWith("\r", StringComparison.Ordinal);
            string line = hadCr ? rawLine.Substring(0, rawLine.Length - 1) : rawLine;
            if (!string.IsNullOrWhiteSpace(line) && TryScrubJsonDocument(line, ctx, out string scrubbedLine))
            {
                jsonLineCount++;
                sb.Append(scrubbedLine);
            }
            else
            {
                sb.Append(ScrubPlainText(line, ctx, isJson: false));
            }
            if (hadCr) sb.Append('\r');
            if (i + 1 < lines.Length) sb.Append('\n');
        }
        if (jsonLineCount == 0) return false;
        result = sb.ToString();
        return true;
    }

    private static JsonNode ScrubJsonNodeRecursive(JsonNode node, string propName, ScrubContext ctx)
    {
        if (node == null) return null;

        if (node is JsonObject obj)
        {
            // If this object looks like a serialized ConfigEntryDto ({section, key, value, default_value}),
            // ensure sensitive config keys scrub their values even when loaded from disk.
            string cfgSection = TryGetStringLeaf(obj, "section");
            string cfgKey = TryGetStringLeaf(obj, "key");
            bool isSensitiveCfgObj = !string.IsNullOrEmpty(cfgKey) && IsSensitiveConfigKey(cfgSection, cfgKey);

            var keys = new List<string>(obj.Count);
            foreach (var kv in obj) keys.Add(kv.Key);
            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[i];
                JsonNode child = obj[k];
                if (child != null)
                {
                    if (isSensitiveCfgObj &&
                        (string.Equals(k, "value", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(k, "default_value", StringComparison.OrdinalIgnoreCase)) &&
                        TryGetExactString(child, out string cfgVal))
                    {
                        child = JsonValue.Create(ScrubConfigValue(cfgSection, cfgKey, cfgVal));
                        obj[k] = child;
                    }
                    else
                    {
                        JsonNode replacement = ScrubJsonNodeRecursive(child, k, ctx);
                        if (!ReferenceEquals(replacement, child))
                        {
                            child = replacement;
                            obj[k] = child;
                        }
                    }
                }

                // Also scrub PII appearing in object property keys (paths, ProfileId, MachineName).
                string scrubbedKey = ScrubPlainText(k, ctx, isJson: true);
                if (!string.Equals(scrubbedKey, k, StringComparison.Ordinal))
                {
                    obj.Remove(k);
                    string finalKey = scrubbedKey;
                    int suffix = 2;
                    while (obj.ContainsKey(finalKey))
                    {
                        finalKey = $"{scrubbedKey}_{suffix++}";
                    }
                    obj[finalKey] = child;
                }
            }
            return obj;
        }

        if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                JsonNode child = arr[i];
                if (child == null) continue;
                // Propagate parent property name so array-wrapped IPs/secrets (e.g. {"ips":["192.168.1.42"]}) retain key context.
                JsonNode replacement = ScrubJsonNodeRecursive(child, propName, ctx);
                if (!ReferenceEquals(replacement, child))
                {
                    arr[i] = replacement;
                }
            }
            return arr;
        }

        if (TryGetExactString(node, out string s))
        {
            string scrubbed = ScrubJsonStringLeaf(s, propName, ctx);
            if (!string.Equals(scrubbed, s, StringComparison.Ordinal))
            {
                return JsonValue.Create(scrubbed);
            }
        }
        return node;
    }

    private static bool TryGetExactString(JsonNode node, out string value)
    {
        value = null;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<JsonElement>(out var el))
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                value = el.GetString();
                return true;
            }
            return false;
        }
        return jv.TryGetValue<string>(out value);
    }

    private static string TryGetStringLeaf(JsonObject obj, string key)
    {
        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && TryGetExactString(kv.Value, out string s))
                return s;
        }
        return null;
    }

    private static string ScrubJsonStringLeaf(string val, string propName, ScrubContext ctx)
    {
        if (string.IsNullOrEmpty(val)) return val;

        if (!string.IsNullOrEmpty(propName))
        {
            if (string.Equals(propName, "profile_id", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "profileId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "aid", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "account_id", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "accountId", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Length >= 12 && !string.Equals(val, "<PROFILE_ID>", StringComparison.Ordinal))
                    return "<PROFILE_ID>";
            }

            if (string.Equals(propName, "profile_name", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "nickname", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "last_aggressor", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "aggressor", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(val, "<PLAYER>", StringComparison.Ordinal))
                    return "<PLAYER>";
            }

            if (string.Equals(propName, "Cookie", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                return "<REDACTED>";
            }

            if (string.Equals(propName, "name", StringComparison.OrdinalIgnoreCase) &&
                ctx != null && !string.IsNullOrWhiteSpace(ctx.ProfileNickname) &&
                string.Equals(val.Trim(), ctx.ProfileNickname.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return "<PLAYER>";
            }

            if (string.Equals(propName, "BackendUrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "ServerUrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "HostUrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "RemoteUrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propName, "MatchmakerUrl", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsLoopbackUrl(val))
                {
                    string u = ScrubUrlHost(val);
                    return ScrubPlainText(u, ctx, isJson: true);
                }
            }
            else if (IsSensitiveConfigKey(propName))
            {
                if (!string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) &&
                    !IsCleanLoopbackConfigValue(val))
                {
                    return "<REDACTED>";
                }
            }
            else if (IsIpContextJsonKey(propName))
            {
                string ipScrubbed = SafeReplace(val, BareIpv4InListRegex, im =>
                    IsLoopbackOrWildcardIp(im.Groups["ip"].Value) ? im.Value : "<REMOTE_IP>");
                ipScrubbed = SafeReplace(ipScrubbed, BareIpv6InListRegex, im =>
                    IsNonLoopbackIpv6(im.Groups["ip"].Value) ? "<REMOTE_IP>" : im.Value);
                return ScrubPlainText(ipScrubbed, ctx, isJson: true);
            }
        }

        return ScrubPlainText(val, ctx, isJson: true);
    }

    private static string ScrubPlainText(string text, ScrubContext ctx, bool isJson)
    {
        if (string.IsNullOrEmpty(text)) return text;

        string s = text;

        // 1. Explicit install root and user profile paths (raw, forward-slash, and JSON-escaped forms)
        if (ctx != null)
        {
            if (!string.IsNullOrWhiteSpace(ctx.GameRootDir))
            {
                s = ReplacePathVariants(s, ctx.GameRootDir, "<SPT_ROOT>");
            }
            if (!string.IsNullOrWhiteSpace(ctx.UserProfileDir))
            {
                s = ReplacePathVariants(s, ctx.UserProfileDir, "<USERPROFILE>");
            }
            if (!string.IsNullOrWhiteSpace(ctx.ProfileId) && ctx.ProfileId.Length >= 8)
            {
                s = ReplaceIgnoreCase(s, ctx.ProfileId, "<PROFILE_ID>");
            }
        }

        // 2. Any remaining C:\Users\<name>, UNC \\HOST\Users\<name>, and Linux/Wine /home/<name> paths
        s = SafeReplace(s, WindowsUserPathRegex, m =>
        {
            if (m.Groups["unchost"].Success)
            {
                return m.Groups["uncslash"].Value + "<HOST>" + m.Groups["mid"].Value + "<USER>";
            }
            return m.Groups["drive"].Value + m.Groups["mid"].Value + "<USER>";
        });

        s = SafeReplace(s, LinuxHomePathRegex, m =>
            m.Groups["drive"].Value + m.Groups["mid"].Value + "<USER>");

        // 2b. Sibling SPT/EFT install roots appearing in shared Player.log or SPT server logs
        s = SafeReplace(s, SiblingSptRootRegex, "<SPT_ROOT>${sep}");

        // 3. Session cookies, tokens, auth headers, CLI tokens
        s = SafeReplace(s, PhpSessIdRegex, "${prefix}<REDACTED>");
        s = SafeReplace(s, AuthHeaderQuotedRegex, "${prefix}${open}${scheme}<REDACTED>");
        s = SafeReplace(s, AuthHeaderRegex, "${prefix}<REDACTED>");
        s = SafeReplace(s, JsonCookieHeaderRegex, "${prefix}<REDACTED>\"");
        s = SafeReplace(s, PlainCookieHeaderRegex, "${prefix}<REDACTED>");
        s = SafeReplace(s, CliTokenRegex, "${prefix}<REDACTED>");
        s = SafeReplace(s, KeyValueTokenRegex, "${prefix}<REDACTED>");

        // 4. Backend/server URLs in config or EFT launch args
        s = SafeReplace(s, JsonBackendUrlRegex, m =>
        {
            string url = m.Groups["url"].Value;
            if (IsLoopbackUrl(url)) return m.Value;
            return m.Groups["prefix"].Value + ScrubUrlHost(url);
        });

        // 5. Generic non-loopback URLs (preserve loopback & known public doc/GitHub domains, always scrub userinfo/secrets)
        s = SafeReplace(s, UrlHostRegex, m =>
        {
            string host = m.Groups["host"].Value;
            bool hasUserInfo = m.Groups["userinfo"].Success;
            if (IsLoopbackHost(host) || IsSafePublicHost(host))
            {
                return hasUserInfo
                    ? m.Groups["scheme"].Value + "<REDACTED>@" + host + m.Groups["port"].Value
                    : m.Value;
            }
            return m.Groups["scheme"].Value + "<REMOTE_HOST>" + m.Groups["port"].Value;
        });

        s = SafeReplace(s, UrlQuerySecretRegex, "${prefix}<REDACTED>");
        s = SafeReplace(s, DiscordWebhookPathRegex, "${prefix}<REDACTED>");

        // 6. IPv4:port, IPv6, keyword-prefixed IPs, and FIKA Cached local IPs / HostResponse IPs / peer logs
        s = SafeReplace(s, CachedLocalIpsRegex, m =>
        {
            string list = m.Groups["list"].Value;
            list = SafeReplace(list, BareIpv4InListRegex, im =>
                IsLoopbackOrWildcardIp(im.Groups["ip"].Value) ? im.Value : "<REMOTE_IP>");
            list = SafeReplace(list, BareIpv6InListRegex, im =>
                IsNonLoopbackIpv6(im.Groups["ip"].Value) ? "<REMOTE_IP>" : im.Value);
            return m.Groups["prefix"].Value + list;
        });

        s = SafeReplace(s, FikaHostResponseIpsRegex, m =>
        {
            string rawList = m.Groups["list"].Value;
            string[] parts = rawList.Split(';');
            for (int pi = 0; pi < parts.Length; pi++)
            {
                string tok = parts[pi].Trim();
                if (tok.Length == 0) continue;
                string cleaned = SafeReplace(tok, BareIpv4InListRegex, im =>
                    IsLoopbackOrWildcardIp(im.Groups["ip"].Value) ? im.Value : "<REMOTE_IP>");
                cleaned = SafeReplace(cleaned, BareIpv6InListRegex, im =>
                    IsNonLoopbackIpv6(im.Groups["ip"].Value) ? "<REMOTE_IP>" : im.Value);
                // Also scrub DDNS/domain hostnames configured in Force IP lists (e.g. myhome.duckdns.org)
                if (string.Equals(cleaned, tok, StringComparison.Ordinal) &&
                    tok.IndexOf('.') > 0 &&
                    !IsLoopbackHost(tok) &&
                    !IsSafePublicHost(tok) &&
                    tok.IndexOf(' ') < 0)
                {
                    cleaned = "<REMOTE_HOST>";
                }
                parts[pi] = cleaned;
            }
            return m.Groups["prefix"].Value + string.Join(";", parts);
        });

        s = SafeReplace(s, FikaPingingCheckingRegex, m =>
        {
            string ip = m.Groups["ip"].Value.Trim('[', ']');
            if (IsLoopbackOrWildcardIp(ip) || IsLoopbackHost(ip)) return m.Value;
            if (SafeIsMatch(BareIpv4InListRegex, ip) || IsNonLoopbackIpv6(ip))
                return m.Groups["prefix"].Value + "<REMOTE_IP>" + m.Groups["suffix"].Value;
            return m.Value;
        });

        s = SafeReplace(s, FikaPingingPickedRegex, m =>
        {
            string ip = m.Groups["ip"].Value.Trim('[', ']');
            if (IsLoopbackOrWildcardIp(ip) || IsLoopbackHost(ip)) return m.Value;
            if (SafeIsMatch(BareIpv4InListRegex, ip) || IsNonLoopbackIpv6(ip))
                return m.Groups["prefix"].Value + "<REMOTE_IP>" + m.Groups["port"].Value;
            return m.Value;
        });

        s = SafeReplace(s, IpWithPortRegex, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (IsLoopbackOrWildcardIp(ip)) return m.Value;
            return "<REMOTE_IP>" + m.Groups["port"].Value;
        });

        s = SafeReplace(s, BracketedIpv6WithPortRegex, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (!IsNonLoopbackIpv6(ip)) return m.Value;
            return "<REMOTE_IP>" + m.Groups["port"].Value;
        });

        s = SafeReplace(s, ContextIpRegex, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (IsLoopbackOrWildcardIp(ip)) return m.Value;
            return m.Groups["prefix"].Value + "<REMOTE_IP>";
        });

        s = SafeReplace(s, ContextIpv6Regex, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (!IsNonLoopbackIpv6(ip)) return m.Value;
            return m.Groups["prefix"].Value + "<REMOTE_IP>";
        });

        s = SafeReplace(s, FikaPeerConnRegex, "${prefix}<PROFILE_ID>");
        s = SafeReplace(s, FikaQueueingProfileRegex, "${prefix}<PLAYER>, <PROFILE_ID>");
        s = SafeReplace(s, FikaPeerConnectedRegex, m =>
        {
            string userPart = m.Groups["user"].Success ? "<PLAYER> " : string.Empty;
            return userPart + m.Groups["prefix"].Value + "<PROFILE_ID>" + m.Groups["suffix"].Value;
        });
        s = SafeReplace(s, FikaRaidCodeRegex, "${prefix}<REDACTED>");

        // 7. Structured JSON profile_id / nickname / last_aggressor fields and SPT profile/session paths
        s = SafeReplace(s, ProfilePathHexRegex, "${prefix}<PROFILE_ID>${suffix}");
        s = SafeReplace(s, WsSessionHexRegex, "${prefix}<PROFILE_ID>");
        s = SafeReplace(s, FikaServerProfileIdRegex, "${prefix}<PROFILE_ID>");
        s = SafeReplace(s, FikaDownloadedProfileRegex, "<PROFILE_ID>${suffix}");
        s = SafeReplace(s, JsonProfileIdRegex, m =>
        {
            string val = m.Groups["val"].Value;
            if (string.Equals(val, "<PROFILE_ID>", StringComparison.Ordinal)) return m.Value;
            return m.Groups["prefix"].Value + "<PROFILE_ID>\"";
        });

        s = SafeReplace(s, JsonPlayerNameRegex, m =>
        {
            string val = m.Groups["val"].Value;
            if (string.Equals(val, "<PLAYER>", StringComparison.Ordinal)) return m.Value;
            return m.Groups["prefix"].Value + "<PLAYER>\"";
        });

        if (ctx != null && !string.IsNullOrWhiteSpace(ctx.ProfileNickname))
        {
            string nick = ctx.ProfileNickname.Trim();
            string jsonEscapedNick = nick.Replace("\\", "\\\\").Replace("\"", "\\\"");

            // Always scrub exact match inside JSON `"name": "<nick>"` (including JSON-escaped quotes).
            s = SafeReplaceDynamic(
                s,
                @"(?<prefix>""name""\s*:\s*"")" + Regex.Escape(jsonEscapedNick) + @"""",
                "${prefix}<PLAYER>\"",
                RegexOptions.IgnoreCase);
            if (!string.Equals(jsonEscapedNick, nick, StringComparison.Ordinal))
            {
                s = SafeReplaceDynamic(
                    s,
                    @"(?<prefix>""name""\s*:\s*"")" + Regex.Escape(nick) + @"""",
                    "${prefix}<PLAYER>\"",
                    RegexOptions.IgnoreCase);
            }

            // Scrub plain-text player nickname occurrences in mod logs (e.g., "player: DEV1", "MainPlayer (DEV1)"),
            // guarding against short/generic nicknames, hyphenated mod identifiers, C# member accesses (Light.shadows),
            // and JSON keys ("<nick>":). Never run uncontextualized whole-word replacement when isJson is true.
            if (nick.Length >= 3 && !GenericNicknameStopwords.Contains(nick) &&
                s.IndexOf(nick, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string escaped = Regex.Escape(nick);
                if (!isJson && nick.Length >= 4)
                {
                    s = SafeReplaceDynamic(
                        s,
                        @"(?<![A-Za-z0-9_\-.])" + escaped + @"(?![A-Za-z0-9_\-]|\.[A-Za-z_]|""\s*:)",
                        "<PLAYER>",
                        RegexOptions.IgnoreCase);
                }
                else
                {
                    s = SafeReplaceDynamic(
                        s,
                        @"(?<prefix>\b(?:player|mainplayer|nickname|profile|account)\s*(?:[:=]\s*|\(\s*))" + escaped + @"(?![A-Za-z0-9_\-]|\.[A-Za-z_]|""\s*:)",
                        "${prefix}<PLAYER>",
                        RegexOptions.IgnoreCase);
                }
            }
        }

        // 8. Local Windows MachineName (when >= 4 chars and not a generic word)
        if (ctx != null && !string.IsNullOrWhiteSpace(ctx.MachineName))
        {
            string machine = ctx.MachineName.Trim();
            if (machine.Length >= 4 &&
                !GenericNicknameStopwords.Contains(machine) &&
                !GenericMachineStopwords.Contains(machine) &&
                s.IndexOf(machine, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string escapedMachine = Regex.Escape(machine);
                s = SafeReplaceDynamic(
                    s,
                    @"(?<![A-Za-z0-9_\-.])" + escapedMachine + @"(?![A-Za-z0-9_\-]|\.[A-Za-z_]|""\s*:)",
                    "<HOST>",
                    RegexOptions.IgnoreCase);
            }
        }

        return s;
    }

    internal static bool IsScrubbableFileExtension(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return false;
        return relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeReplace(string input, Regex regex, string replacement)
    {
        try { return regex.Replace(input, replacement); }
        catch (RegexMatchTimeoutException)
        {
            if (input.IndexOf('\n') < 0) return input;
            var lines = input.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                try { lines[i] = regex.Replace(lines[i], replacement); }
                catch (RegexMatchTimeoutException) { }
            }
            return string.Join("\n", lines);
        }
    }

    private static string SafeReplace(string input, Regex regex, MatchEvaluator evaluator)
    {
        try { return regex.Replace(input, evaluator); }
        catch (RegexMatchTimeoutException)
        {
            if (input.IndexOf('\n') < 0) return input;
            var lines = input.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                try { lines[i] = regex.Replace(lines[i], evaluator); }
                catch (RegexMatchTimeoutException) { }
            }
            return string.Join("\n", lines);
        }
    }

    private static string SafeReplace(string input, Regex regex, MatchEvaluator evaluator, int count)
    {
        try { return regex.Replace(input, evaluator, count); }
        catch (RegexMatchTimeoutException) { return input; }
    }

    private static string SafeReplaceDynamic(string input, string pattern, string replacement, RegexOptions options)
    {
        try { return Regex.Replace(input, pattern, replacement, options, RegexTimeout); }
        catch (RegexMatchTimeoutException) { return input; }
    }

    private static bool SafeIsMatch(Regex regex, string input)
    {
        try { return regex.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static Match SafeMatch(Regex regex, string input)
    {
        try { return regex.Match(input); }
        catch (RegexMatchTimeoutException) { return Match.Empty; }
    }

    private static string ReplacePathVariants(string text, string rawPath, string replacement)
    {
        string trimmed = rawPath.Trim().TrimEnd('\\', '/');
        if (trimmed.Length < 4) return text;

        string backslash = trimmed.Replace('/', '\\');
        string jsonEscaped = backslash.Replace("\\", "\\\\");
        string forward = trimmed.Replace('\\', '/');

        string s = ReplaceIgnoreCase(text, jsonEscaped, replacement);
        s = ReplaceIgnoreCase(s, backslash, replacement);
        s = ReplaceIgnoreCase(s, forward, replacement);
        return s;
    }

    private static string ReplaceIgnoreCase(string source, string oldValue, string newValue)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(oldValue)) return source;
        int idx = source.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return source;

        var sb = new System.Text.StringBuilder(source.Length);
        int pos = 0;
        while (idx >= 0)
        {
            sb.Append(source, pos, idx - pos);
            sb.Append(newValue);
            pos = idx + oldValue.Length;
            idx = source.IndexOf(oldValue, pos, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(source, pos, source.Length - pos);
        return sb.ToString();
    }

    private static bool IsCleanLoopbackConfigValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();

        if (IsLoopbackHost(trimmed))
        {
            return true;
        }

        string toParse = trimmed;
        if (trimmed.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            if (trimmed.IndexOfAny(new[] { '/', '?', '#', '@', ' ', '\t', '\r', '\n' }) >= 0)
            {
                return false;
            }
            toParse = "http://" + trimmed;
        }

        if (!Uri.TryCreate(toParse, UriKind.Absolute, out Uri uri)) return false;
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "tcp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "udp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (string.IsNullOrEmpty(uri.Host) || !IsLoopbackHost(uri.Host)) return false;
        if (!string.IsNullOrEmpty(uri.Query) &&
            (SafeIsMatch(UrlQuerySecretRegex, uri.Query) || SafeIsMatch(PhpSessIdRegex, uri.Query)))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(uri.AbsolutePath) && SafeIsMatch(DiscordWebhookPathRegex, uri.AbsolutePath))
        {
            return false;
        }
        return true;
    }

    private static bool IsLoopbackUrl(string url)
    {
        var m = SafeMatch(UrlHostRegex, url);
        return m.Success && !m.Groups["userinfo"].Success && IsLoopbackHost(m.Groups["host"].Value);
    }

    private static string ScrubUrlHost(string url)
    {
        return SafeReplace(url, UrlHostRegex, m =>
        {
            string host = m.Groups["host"].Value;
            bool hasUserInfo = m.Groups["userinfo"].Success;
            if (IsLoopbackHost(host))
            {
                return hasUserInfo
                    ? m.Groups["scheme"].Value + "<REDACTED>@" + host + m.Groups["port"].Value
                    : m.Value;
            }
            return m.Groups["scheme"].Value + "<REMOTE_HOST>" + m.Groups["port"].Value;
        }, 1);
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string h = host.Trim().Trim('[', ']');
        return string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(h, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(h, "::1", StringComparison.Ordinal)
            || string.Equals(h, "0.0.0.0", StringComparison.Ordinal);
    }

    private static bool IsLoopbackOrWildcardIp(string ip)
    {
        return string.Equals(ip, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(ip, "0.0.0.0", StringComparison.Ordinal)
            || string.Equals(ip, "255.255.255.255", StringComparison.Ordinal);
    }

    private static bool IsNonLoopbackIpv6(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        string trimmed = ip.Trim().Trim('[', ']');
        int pct = trimmed.IndexOf('%');
        if (pct >= 0) trimmed = trimmed.Substring(0, pct);
        if (trimmed.IndexOf(':') < 0) return false;
        if (!System.Net.IPAddress.TryParse(trimmed, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return false;
        }
        if (System.Net.IPAddress.IsLoopback(parsed) || parsed.Equals(System.Net.IPAddress.IPv6Any))
        {
            return false;
        }
        if (parsed.IsIPv4MappedToIPv6)
        {
            return !IsLoopbackOrWildcardIp(parsed.MapToIPv4().ToString());
        }
        return true;
    }

    private static bool IsSafePublicHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        string h = host.Trim().ToLowerInvariant();
        if (SafePublicDomains.Contains(h)) return true;
        foreach (string dom in SafePublicDomains)
        {
            if (h.EndsWith("." + dom, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
