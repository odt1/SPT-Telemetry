using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace OdtTelemetry.Core;

internal sealed class ScrubContext
{
    public string UserProfileDir { get; set; }
    public string GameRootDir { get; set; }
    public string ProfileId { get; set; }
    public string ProfileNickname { get; set; }
}

// Pure-C# privacy redactor for shareable replay bundles (.zip) and launch arguments.
// Zero Unity dependencies so it can be unit-tested directly by Telemetry.Tests.
internal static class PrivacyScrubber
{
    private static readonly Regex WindowsUserPathRegex = new(
        @"(?<prefix>[A-Za-z]:(?:\\\\|\\|/)Users(?:\\\\|\\|/))(?<user>[^\\/\r\n""'<>|]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PhpSessIdRegex = new(
        @"(?<prefix>\bPHPSESSID\s*[=:]\s*)(?<val>[A-Za-z0-9._\-]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuthHeaderRegex = new(
        @"(?<prefix>(?:\bAuthorization|\bX-Api-Key|\bApiKey|\bAccessToken|\bRefreshToken|\bSessionToken|\bSessionId|\bPassword|\bPasswd|\bSecret|\bWebhookUrl)\s*""?\s*[:=]\s*""?(?:Bearer\s+)?)(?<val>[A-Za-z0-9._\-+/=:?&#]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CliTokenRegex = new(
        @"(?<prefix>(?:-token|--token|-session|--session)[=\s]+""?)(?<val>[^""\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsonBackendUrlRegex = new(
        @"(?<prefix>""?(?:BackendUrl|ServerUrl|HostUrl|RemoteUrl|MatchmakerUrl|WebhookUrl)""?\s*[:=]\s*""?)(?<url>https?://[^""'\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UrlHostRegex = new(
        @"(?<scheme>(?:https?|wss?|udp|tcp)://)(?<host>[^/\s""'<>:,}]+)(?<port>:\d{2,5})?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IpWithPortRegex = new(
        @"(?<![\d.])(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?<port>:\d{2,5})\b",
        RegexOptions.Compiled);

    private static readonly Regex ContextIpRegex = new(
        @"(?<prefix>\b(?:ip|host|endpoint|peer|remote|server|client|address|connect(?:ing|ed)?\s+to)\s*""?\s*[:=]\s*""?)(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?![\d.])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsonProfileIdRegex = new(
        @"(?<prefix>""(?:profile_id|profileId|aid|account_id|accountId)""\s*:\s*"")(?<val>[A-Za-z0-9_\-]{12,})""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsonPlayerNameRegex = new(
        @"(?<prefix>""(?:profile_name|nickname)""\s*:\s*"")(?<val>[^""\r\n]{1,64})""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericNicknameStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "bot", "scav", "usec", "bear", "pmc", "player", "main", "true", "false", "null", "none",
        "error", "info", "warn", "debug", "test", "user", "admin", "default", "system", "unity",
        "client", "server", "local", "game", "raid", "boss", "sniper", "raider", "rogue"
    };

    private static readonly HashSet<string> SafePublicDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "raw.githubusercontent.com",
        "sp-tarkov.com",
        "hub.sp-tarkov.com",
        "forge.sp-tarkov.com",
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
        "authkey",
        "sessionid"
    };

    internal static bool IsSensitiveConfigKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        string normalized = key.Replace(" ", string.Empty).Replace("-", string.Empty);
        for (int i = 0; i < SensitiveConfigKeyTokens.Length; i++)
        {
            if (normalized.IndexOf(SensitiveConfigKeyTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    internal static string ScrubConfigValue(string key, string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (IsSensitiveConfigKey(key))
        {
            if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                value.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                value.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0)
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
                arg.StartsWith("--token=", StringComparison.OrdinalIgnoreCase))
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

    internal static string ScrubText(string text, ScrubContext ctx)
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

        // 2. Any remaining C:\Users\<name> paths
        s = WindowsUserPathRegex.Replace(s, "${prefix}<USER>");

        // 3. Session cookies, tokens, auth headers, CLI tokens
        s = PhpSessIdRegex.Replace(s, "${prefix}<REDACTED>");
        s = AuthHeaderRegex.Replace(s, "${prefix}<REDACTED>");
        s = CliTokenRegex.Replace(s, "${prefix}<REDACTED>");

        // 4. Backend/server URLs in config or EFT launch args
        s = JsonBackendUrlRegex.Replace(s, m =>
        {
            string url = m.Groups["url"].Value;
            if (IsLoopbackUrl(url)) return m.Value;
            return m.Groups["prefix"].Value + ScrubUrlHost(url);
        });

        // 5. Generic non-loopback URLs (preserve loopback & known public doc/GitHub domains)
        s = UrlHostRegex.Replace(s, m =>
        {
            string host = m.Groups["host"].Value;
            if (IsLoopbackHost(host) || IsSafePublicHost(host)) return m.Value;
            return m.Groups["scheme"].Value + "<REMOTE_HOST>" + m.Groups["port"].Value;
        });

        // 6. IPv4:port and keyword-prefixed IPv4 (avoids touching version numbers like 0.16.9.40743)
        s = IpWithPortRegex.Replace(s, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (IsLoopbackOrWildcardIp(ip)) return m.Value;
            return "<REMOTE_IP>" + m.Groups["port"].Value;
        });

        s = ContextIpRegex.Replace(s, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (IsLoopbackOrWildcardIp(ip)) return m.Value;
            return m.Groups["prefix"].Value + "<REMOTE_IP>";
        });

        // 7. Structured JSON profile_id / nickname fields
        s = JsonProfileIdRegex.Replace(s, m =>
        {
            string val = m.Groups["val"].Value;
            if (string.Equals(val, "<PROFILE_ID>", StringComparison.Ordinal)) return m.Value;
            return m.Groups["prefix"].Value + "<PROFILE_ID>\"";
        });

        s = JsonPlayerNameRegex.Replace(s, m =>
        {
            string val = m.Groups["val"].Value;
            if (string.Equals(val, "<PLAYER>", StringComparison.Ordinal)) return m.Value;
            return m.Groups["prefix"].Value + "<PLAYER>\"";
        });

        if (ctx != null && !string.IsNullOrWhiteSpace(ctx.ProfileNickname))
        {
            string nick = ctx.ProfileNickname.Trim();
            // Always scrub exact match inside JSON `"name": "<nick>"`
            s = ReplaceIgnoreCase(s, "\"name\": \"" + nick + "\"", "\"name\": \"<PLAYER>\"");
            s = ReplaceIgnoreCase(s, "\"name\":\"" + nick + "\"", "\"name\":\"<PLAYER>\"");

            // Also scrub plain-text player nickname occurrences in mod logs (e.g., "player: DEV1", "MainPlayer (DEV1)"),
            // guarding against short/generic nicknames or hyphenated mod identifiers like "ODT-Telemetry".
            if (nick.Length >= 3 && !GenericNicknameStopwords.Contains(nick) &&
                s.IndexOf(nick, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string escaped = Regex.Escape(nick);
                if (nick.Length >= 4)
                {
                    s = Regex.Replace(
                        s,
                        @"(?<![A-Za-z0-9_\-])" + escaped + @"(?![A-Za-z0-9_\-])",
                        "<PLAYER>",
                        RegexOptions.IgnoreCase);
                }
                else
                {
                    s = Regex.Replace(
                        s,
                        @"(?<prefix>\b(?:player|mainplayer|nickname|profile|account)\s*(?:[:=]\s*|\(\s*))" + escaped + @"(?![A-Za-z0-9_\-])",
                        "${prefix}<PLAYER>",
                        RegexOptions.IgnoreCase);
                }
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
            || relativePath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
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

    private static bool IsLoopbackUrl(string url)
    {
        var m = UrlHostRegex.Match(url);
        return m.Success && IsLoopbackHost(m.Groups["host"].Value);
    }

    private static string ScrubUrlHost(string url)
    {
        return UrlHostRegex.Replace(url, m =>
        {
            string host = m.Groups["host"].Value;
            if (IsLoopbackHost(host)) return m.Value;
            return m.Groups["scheme"].Value + "<REMOTE_HOST>" + m.Groups["port"].Value;
        }, 1);
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return true;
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
