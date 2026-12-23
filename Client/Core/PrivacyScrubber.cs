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

    private static readonly Regex AuthHeaderRegex = new(
        @"(?<prefix>(?<![?&])(?:\bAuthorization|\bX-Api-Key|\bApiKey|\bapi_key|\bAccessToken|\baccess_token|\bRefreshToken|\brefresh_token|\bSessionToken|\bsession_token|\bSessionId|\bsession_id|\bAuthToken|\bauth_token|\bPassword|\bPasswd|\bSecret|\bWebhookUrl|\bwebhook_url)\s*""?\s*[:=]\s*""?(?:(?:Bearer|Basic)\s+)?)(?<val>[A-Za-z0-9._\-+/=:?&#]{6,})",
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
        @"(?<prefix>(?:-token|--token|-session|--session)[=\s]+""?)(?<val>[^""\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex KeyValueTokenRegex = new(
        @"(?<prefix>\bkey\s*:\s*(?:token|session|password|passwd|secret|apikey|api_key|auth)\s+value\s*:\s*""?)(?<val>[^""\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex JsonBackendUrlRegex = new(
        @"(?<prefix>""?(?:BackendUrl|ServerUrl|HostUrl|RemoteUrl|MatchmakerUrl|WebhookUrl)""?\s*[:=]\s*""?)(?<url>https?://[^""'\s,}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UrlHostRegex = new(
        @"(?<scheme>(?:https?|wss?|udp|tcp)://)(?:(?<userinfo>[^/\s""'<>?#)\]}@;]+)@)?(?<host>\[[0-9A-Fa-f:.]+\]|[^/\s""'<>:,}?#)\]\[;]+)(?<port>:\d{2,5})?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UrlQuerySecretRegex = new(
        @"(?<prefix>[?&](?:token|api_key|apikey|key|auth|auth_token|access_token|refresh_token|sig|secret|password|session|session_id|session_token)=)(?<val>[^&\s""'<>#)\]}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex DiscordWebhookPathRegex = new(
        @"(?<prefix>/api/(?:v\d+/)?webhooks/\d+/)(?<token>[^/\s""'<>?#)\]}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex IpWithPortRegex = new(
        @"(?<![\d.])(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?<port>:\d{2,5})\b",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ContextIpRegex = new(
        @"(?<prefix>\b(?:(?:ip|host|endpoint|peer|remote|server|client|address)\s*""?\s*[:=]\s*""?|connect(?:ing|ed)?\s+to(?:\s*[:=]\s*|\s+)""?))(?<ip>(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})(?![\d.])",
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

        // 3. Session cookies, tokens, auth headers, CLI tokens
        s = SafeReplace(s, PhpSessIdRegex, "${prefix}<REDACTED>");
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

        // 6. IPv4:port and keyword-prefixed IPv4 (avoids touching version numbers like 0.16.9.40743)
        s = SafeReplace(s, IpWithPortRegex, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (IsLoopbackOrWildcardIp(ip)) return m.Value;
            return "<REMOTE_IP>" + m.Groups["port"].Value;
        });

        s = SafeReplace(s, ContextIpRegex, m =>
        {
            string ip = m.Groups["ip"].Value;
            if (IsLoopbackOrWildcardIp(ip)) return m.Value;
            return m.Groups["prefix"].Value + "<REMOTE_IP>";
        });

        // 7. Structured JSON profile_id / nickname / last_aggressor fields and SPT profile filenames
        s = SafeReplace(s, ProfilePathHexRegex, "${prefix}<PROFILE_ID>${suffix}");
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
        catch (RegexMatchTimeoutException) { return input; }
    }

    private static string SafeReplace(string input, Regex regex, MatchEvaluator evaluator)
    {
        try { return regex.Replace(input, evaluator); }
        catch (RegexMatchTimeoutException) { return input; }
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
