/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Text.RegularExpressions;

namespace Launcher.Infrastructure.Network;

internal sealed record SystemProxyConfiguration(
    string? EnvironmentHttpProxy,
    string? EnvironmentHttpsProxy,
    string? EnvironmentAllProxy,
    string? EnvironmentNoProxy,
    bool AutoDetect,
    string? AutoConfigUrl,
    string? ManualProxy,
    string? ManualBypass)
{
    public static SystemProxyConfiguration Direct { get; } = new(
        EnvironmentHttpProxy: null,
        EnvironmentHttpsProxy: null,
        EnvironmentAllProxy: null,
        EnvironmentNoProxy: null,
        AutoDetect: false,
        AutoConfigUrl: null,
        ManualProxy: null,
        ManualBypass: null);

    public bool HasEnvironmentProxy =>
        !string.IsNullOrWhiteSpace(EnvironmentHttpProxy)
        || !string.IsNullOrWhiteSpace(EnvironmentHttpsProxy)
        || !string.IsNullOrWhiteSpace(EnvironmentAllProxy);

    public bool HasManualProxy => !string.IsNullOrWhiteSpace(ManualProxy);

    public bool HasAutoConfigUrl => !string.IsNullOrWhiteSpace(AutoConfigUrl);

    /// <summary>
    /// 返回不含任何账号、密码或查询参数的安全摘要，供日志输出。
    /// </summary>
    public string CreateSafeDiagnosticSummary()
    {
        if (HasEnvironmentProxy)
        {
            return $"Mode=Environment Http={SanitizeProxySummary(EnvironmentHttpProxy)} Https={SanitizeProxySummary(EnvironmentHttpsProxy)} All={SanitizeProxySummary(EnvironmentAllProxy)} HasNoProxy={!string.IsNullOrWhiteSpace(EnvironmentNoProxy)}";
        }

        var mode = HasAutoConfigUrl
            ? (HasManualProxy ? "PacAndManual" : "Pac")
            : HasManualProxy
                ? "Manual"
                : AutoDetect
                    ? "AutoDetect"
                    : "Direct";

        return $"Mode={mode} AutoDetect={AutoDetect} HasAutoConfigUrl={HasAutoConfigUrl} Manual={SanitizeManualSummary(ManualProxy)} HasBypass={!string.IsNullOrWhiteSpace(ManualBypass)}";
    }

    private static string SanitizeProxySummary(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "none";

        return SystemProxyRuleSet.TryParseProxyEndpoint(value, defaultScheme: "http", out var endpoint)
            ? FormatEndpointForSummary(endpoint.Uri)
            : "invalid";
    }

    private static string SanitizeManualSummary(string? manualProxy)
    {
        if (string.IsNullOrWhiteSpace(manualProxy))
            return "none";

        var entries = SystemProxyRuleSet.ParseManualEndpoints(manualProxy);
        if (entries.IsEmpty)
            return "invalid";

        var parts = new List<string>(3);
        if (entries.Http is { } http)
            parts.Add($"http={FormatEndpointForSummary(http.Uri)}");
        if (entries.Https is { } https)
            parts.Add($"https={FormatEndpointForSummary(https.Uri)}");
        if (entries.Socks is { } socks)
            parts.Add($"socks={FormatEndpointForSummary(socks.Uri)}");
        return string.Join(";", parts);
    }

    private static string FormatEndpointForSummary(Uri uri)
    {
        var host = uri.IdnHost.Contains(':', StringComparison.Ordinal)
            ? $"[{uri.IdnHost}]"
            : uri.IdnHost;
        return $"{uri.Scheme}://{host}:{uri.Port}";
    }
}

internal readonly record struct ParsedProxyEndpoint(Uri Uri, NetworkCredential? Credentials);

internal readonly record struct ManualProxyEndpoints(
    ParsedProxyEndpoint? Http,
    ParsedProxyEndpoint? Https,
    ParsedProxyEndpoint? Socks)
{
    public bool IsEmpty => Http is null && Https is null && Socks is null;
}

internal sealed class SystemProxyRuleSet
{
    private readonly ParsedProxyEndpoint? envHttp;
    private readonly ParsedProxyEndpoint? envHttps;
    private readonly ParsedProxyEndpoint? envAll;
    private readonly NoProxyRule[] envNoProxyRules;

    private readonly ManualProxyEndpoints manualEndpoints;
    private readonly bool bypassLocal;
    private readonly BypassPattern[] manualBypassPatterns;

    public SystemProxyRuleSet(SystemProxyConfiguration configuration)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

        if (configuration.HasEnvironmentProxy)
        {
            TryParseProxyEndpoint(configuration.EnvironmentHttpProxy, "http", out var parsedHttp);
            TryParseProxyEndpoint(configuration.EnvironmentHttpsProxy, "http", out var parsedHttps);
            TryParseProxyEndpoint(configuration.EnvironmentAllProxy, "http", out var parsedAll);
            envHttp = parsedHttp.Uri is not null ? parsedHttp : null;
            envHttps = parsedHttps.Uri is not null ? parsedHttps : null;
            envAll = parsedAll.Uri is not null ? parsedAll : null;
            envNoProxyRules = ParseNoProxyRules(configuration.EnvironmentNoProxy);
            manualEndpoints = default;
            manualBypassPatterns = [];
            return;
        }

        envNoProxyRules = [];
        manualEndpoints = ParseManualEndpoints(configuration.ManualProxy);
        (bypassLocal, manualBypassPatterns) = ParseManualBypass(configuration.ManualBypass);
    }

    public SystemProxyConfiguration Configuration { get; }

    public bool UsesEnvironmentProxy => Configuration.HasEnvironmentProxy;

    public bool UsesPac => !UsesEnvironmentProxy && Configuration.HasAutoConfigUrl;

    public bool UsesManualProxy => !UsesEnvironmentProxy && !manualEndpoints.IsEmpty;

    /// <summary>
    /// 仅在未配置环境变量、未配置 PAC 且未配置手动代理时，才考虑 WPAD 自动探测，
    /// 避免 Windows 10/11 默认 AutoDetect=True 在手动代理模式下引发无意义的 WPAD 阻塞。
    /// </summary>
    public bool UsesAutoDetectOnly =>
        !UsesEnvironmentProxy
        && !Configuration.HasAutoConfigUrl
        && manualEndpoints.IsEmpty
        && Configuration.AutoDetect;

    public bool IsDirectOnly =>
        !UsesEnvironmentProxy
        && !UsesPac
        && !UsesManualProxy
        && !UsesAutoDetectOnly;

    public bool IsStaticBypassed(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (UsesEnvironmentProxy)
        {
            if (IsMatchedByNoProxy(destination, envNoProxyRules))
                return true;

            return SelectEnvironmentEndpoint(destination) is null;
        }

        if (IsDirectOnly)
            return true;

        if (UsesPac || UsesAutoDetectOnly)
            return false;

        if (IsMatchedByManualBypass(destination))
            return true;

        return SelectManualEndpoint(destination) is null;
    }

    public ParsedProxyEndpoint? ResolveStaticProxy(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (UsesEnvironmentProxy)
        {
            return IsMatchedByNoProxy(destination, envNoProxyRules)
                ? null
                : SelectEnvironmentEndpoint(destination);
        }

        if (!UsesManualProxy || IsMatchedByManualBypass(destination))
            return null;

        return SelectManualEndpoint(destination);
    }

    public NetworkCredential? TryGetCredentialsForProxy(Uri proxyUri)
    {
        if (proxyUri is null)
            return null;

        if (MatchesProxyUri(envHttps, proxyUri))
            return envHttps!.Value.Credentials;
        if (MatchesProxyUri(envHttp, proxyUri))
            return envHttp!.Value.Credentials;
        if (MatchesProxyUri(envAll, proxyUri))
            return envAll!.Value.Credentials;
        if (MatchesProxyUri(manualEndpoints.Https, proxyUri))
            return manualEndpoints.Https!.Value.Credentials;
        if (MatchesProxyUri(manualEndpoints.Http, proxyUri))
            return manualEndpoints.Http!.Value.Credentials;
        if (MatchesProxyUri(manualEndpoints.Socks, proxyUri))
            return manualEndpoints.Socks!.Value.Credentials;

        return null;
    }

    private static bool MatchesProxyUri(ParsedProxyEndpoint? candidate, Uri target)
    {
        if (candidate is not { Credentials: not null } endpoint)
            return false;

        return string.Equals(endpoint.Uri.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(endpoint.Uri.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
            && endpoint.Uri.Port == target.Port;
    }

    private ParsedProxyEndpoint? SelectEnvironmentEndpoint(Uri destination)
    {
        return IsSecureScheme(destination.Scheme)
            ? envHttps ?? envAll
            : envHttp ?? envAll;
    }

    private ParsedProxyEndpoint? SelectManualEndpoint(Uri destination)
    {
        return IsSecureScheme(destination.Scheme)
            ? manualEndpoints.Https ?? manualEndpoints.Socks
            : manualEndpoints.Http ?? manualEndpoints.Socks;
    }

    private static bool IsSecureScheme(string scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        || string.Equals(scheme, "wss", StringComparison.OrdinalIgnoreCase);

    private bool IsMatchedByManualBypass(Uri destination)
    {
        var host = destination.IdnHost;
        if (bypassLocal && IsLocalHost(host))
            return true;

        var hostWithPort = host.Contains(':', StringComparison.Ordinal)
            ? $"[{host}]:{destination.Port}"
            : $"{host}:{destination.Port}";
        foreach (var pattern in manualBypassPatterns)
        {
            if (pattern.IsMatch(host, hostWithPort, destination.Scheme))
                return true;
        }

        return false;
    }

    private static bool IsLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (IPAddress.TryParse(host, out var ip))
            return IPAddress.IsLoopback(ip);

        // WinINet <local> 规则：不包含点号的主机名视为本地主机。
        return !host.Contains('.', StringComparison.Ordinal);
    }

    internal static ManualProxyEndpoints ParseManualEndpoints(string? manualProxy)
    {
        if (string.IsNullOrWhiteSpace(manualProxy))
            return default;

        var trimmed = manualProxy.Trim();
        if (!IsPerSchemeManualProxyList(trimmed))
        {
            if (!TryParseProxyEndpoint(trimmed, defaultScheme: "http", out var single))
                return default;

            return single.Uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase)
                ? new ManualProxyEndpoints(Http: null, Https: null, Socks: single)
                : new ManualProxyEndpoints(Http: single, Https: single, Socks: null);
        }

        ParsedProxyEndpoint? http = null;
        ParsedProxyEndpoint? https = null;
        ParsedProxyEndpoint? socks = null;

        foreach (var segment in trimmed.Split([';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0 || equalsIndex >= segment.Length - 1)
                continue;

            var key = segment[..equalsIndex].Trim().ToLowerInvariant();
            var rawValue = segment[(equalsIndex + 1)..].Trim();
            switch (key)
            {
                case "http":
                    if (TryParseProxyEndpoint(rawValue, defaultScheme: "http", out var parsedHttp))
                        http = parsedHttp;
                    break;
                case "https":
                    if (TryParseProxyEndpoint(rawValue, defaultScheme: "http", out var parsedHttps))
                        https = parsedHttps;
                    break;
                case "socks":
                case "socks4":
                case "socks4a":
                case "socks5":
                case "socks5h":
                    var defaultSocksScheme = key is "socks" or "socks5h" ? "socks5" : key;
                    if (TryParseProxyEndpoint(rawValue, defaultScheme: defaultSocksScheme, out var parsedSocks))
                        socks = parsedSocks;
                    break;
            }
        }

        return new ManualProxyEndpoints(http, https, socks);
    }

    private static bool IsPerSchemeManualProxyList(string value)
    {
        foreach (var segment in value.Split([';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equalsIndex = segment.IndexOf('=');
            if (equalsIndex <= 0)
                continue;

            var key = segment[..equalsIndex].Trim();
            if (key.Equals("http", StringComparison.OrdinalIgnoreCase)
                || key.Equals("https", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ftp", StringComparison.OrdinalIgnoreCase)
                || key.Equals("socks", StringComparison.OrdinalIgnoreCase)
                || key.Equals("socks4", StringComparison.OrdinalIgnoreCase)
                || key.Equals("socks4a", StringComparison.OrdinalIgnoreCase)
                || key.Equals("socks5", StringComparison.OrdinalIgnoreCase)
                || key.Equals("socks5h", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryParseProxyEndpoint(
        string? rawValue,
        string defaultScheme,
        out ParsedProxyEndpoint endpoint)
    {
        endpoint = default;
        if (string.IsNullOrWhiteSpace(rawValue))
            return false;

        var candidate = rawValue.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
            candidate = $"{defaultScheme}://{candidate}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed))
            return false;

        var normalizedScheme = parsed.Scheme.ToLowerInvariant();
        if (normalizedScheme == "socks5h")
        {
            var builder = new UriBuilder(parsed) { Scheme = "socks5" };
            parsed = builder.Uri;
            normalizedScheme = "socks5";
        }
        else if (normalizedScheme == "socks")
        {
            var builder = new UriBuilder(parsed) { Scheme = "socks5" };
            parsed = builder.Uri;
            normalizedScheme = "socks5";
        }

        if (normalizedScheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5"))
            return false;

        if (string.IsNullOrWhiteSpace(parsed.Host) || parsed.Port <= 0)
            return false;

        NetworkCredential? credentials = null;
        var cleanUri = parsed;
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            var colon = parsed.UserInfo.IndexOf(':');
            var user = colon >= 0 ? Uri.UnescapeDataString(parsed.UserInfo[..colon]) : Uri.UnescapeDataString(parsed.UserInfo);
            var pass = colon >= 0 ? Uri.UnescapeDataString(parsed.UserInfo[(colon + 1)..]) : string.Empty;
            credentials = new NetworkCredential(user, pass);

            var cleanBuilder = new UriBuilder(parsed)
            {
                UserName = string.Empty,
                Password = string.Empty
            };
            cleanUri = cleanBuilder.Uri;
        }

        endpoint = new ParsedProxyEndpoint(cleanUri, credentials);
        return true;
    }

    /// <summary>
    /// 解析 WinHTTP <c>WinHttpGetProxyForUrl</c> 返回的代理列表（例如 "PROXY 127.0.0.1:7890; DIRECT"、"127.0.0.1:7890" 或 "http=127.0.0.1:7890;https=127.0.0.1:7891"）。
    /// </summary>
    internal static Uri? ParseWinHttpProxyList(string? proxyList, string? destinationScheme = null)
    {
        if (string.IsNullOrWhiteSpace(proxyList))
            return null;

        if (IsPerSchemeManualProxyList(proxyList))
        {
            var manual = ParseManualEndpoints(proxyList);
            if (!manual.IsEmpty)
            {
                var secure = destinationScheme is not null && IsSecureScheme(destinationScheme);
                var selected = secure ? manual.Https ?? manual.Socks : manual.Http ?? manual.Socks;
                return selected?.Uri;
            }
        }

        foreach (var rawEntry in proxyList.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = rawEntry.Trim();
            if (entry.Length == 0 || string.Equals(entry, "DIRECT", StringComparison.OrdinalIgnoreCase))
                return null;

            var defaultScheme = "http";
            if (entry.StartsWith("PROXY ", StringComparison.OrdinalIgnoreCase))
            {
                entry = entry[6..].Trim();
            }
            else if (entry.StartsWith("HTTPS ", StringComparison.OrdinalIgnoreCase))
            {
                defaultScheme = "https";
                entry = entry[6..].Trim();
            }
            else if (entry.StartsWith("SOCKS5 ", StringComparison.OrdinalIgnoreCase)
                || entry.StartsWith("SOCKS ", StringComparison.OrdinalIgnoreCase))
            {
                defaultScheme = "socks5";
                var space = entry.IndexOf(' ');
                entry = entry[(space + 1)..].Trim();
            }
            else if (entry.StartsWith("SOCKS4 ", StringComparison.OrdinalIgnoreCase))
            {
                defaultScheme = "socks4";
                entry = entry[7..].Trim();
            }

            if (TryParseProxyEndpoint(entry, defaultScheme, out var endpoint))
                return endpoint.Uri;
        }

        return null;
    }

    private static (bool BypassLocal, BypassPattern[] Patterns) ParseManualBypass(string? rawBypass)
    {
        if (string.IsNullOrWhiteSpace(rawBypass))
            return (false, []);

        var bypassLocal = false;
        var patterns = new List<BypassPattern>();

        foreach (var rawEntry in rawBypass.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(rawEntry, "<local>", StringComparison.OrdinalIgnoreCase))
            {
                bypassLocal = true;
                continue;
            }

            if (BypassPattern.TryCreate(rawEntry, out var pattern))
                patterns.Add(pattern);
        }

        return (bypassLocal, patterns.ToArray());
    }

    private static NoProxyRule[] ParseNoProxyRules(string? rawNoProxy)
    {
        if (string.IsNullOrWhiteSpace(rawNoProxy))
            return [];

        var rules = new List<NoProxyRule>();
        foreach (var rawEntry in rawNoProxy.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = rawEntry.Trim();
            if (entry.Length == 0)
                continue;

            if (entry == "*")
            {
                rules.Add(new NoProxyRule(MatchAll: true, HostSuffix: string.Empty, Port: null));
                continue;
            }

            string hostPart = entry;
            int? port = null;
            if (entry.StartsWith('[') && entry.Contains(']'))
            {
                var closeBracket = entry.IndexOf(']');
                hostPart = entry[1..closeBracket];
                if (closeBracket + 2 <= entry.Length && entry[closeBracket + 1] == ':'
                    && int.TryParse(entry[(closeBracket + 2)..], out var parsedPort))
                {
                    port = parsedPort;
                }
            }
            else
            {
                var colon = entry.LastIndexOf(':');
                if (colon > 0 && entry.IndexOf(':') == colon
                    && int.TryParse(entry[(colon + 1)..], out var parsedPort))
                {
                    hostPart = entry[..colon];
                    port = parsedPort;
                }
            }

            hostPart = hostPart.TrimStart('.');
            if (hostPart.Length > 0)
                rules.Add(new NoProxyRule(MatchAll: false, HostSuffix: hostPart, Port: port));
        }

        return rules.ToArray();
    }

    private static bool IsMatchedByNoProxy(Uri destination, NoProxyRule[] rules)
    {
        if (rules.Length == 0)
            return false;

        var host = destination.IdnHost;
        foreach (var rule in rules)
        {
            if (rule.MatchAll)
                return true;

            if (rule.Port is { } port && destination.Port != port)
                continue;

            if (string.Equals(host, rule.HostSuffix, StringComparison.OrdinalIgnoreCase))
                return true;

            if (host.Length > rule.HostSuffix.Length
                && host.EndsWith(rule.HostSuffix, StringComparison.OrdinalIgnoreCase)
                && host[host.Length - rule.HostSuffix.Length - 1] == '.')
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct NoProxyRule(bool MatchAll, string HostSuffix, int? Port);

    private sealed class BypassPattern
    {
        private readonly string? schemeFilter;
        private readonly bool includesPort;
        private readonly Regex regex;

        private BypassPattern(string? schemeFilter, bool includesPort, Regex regex)
        {
            this.schemeFilter = schemeFilter;
            this.includesPort = includesPort;
            this.regex = regex;
        }

        public static bool TryCreate(string rawEntry, out BypassPattern pattern)
        {
            pattern = null!;
            var entry = rawEntry.Trim();
            if (entry.Length == 0)
                return false;

            string? scheme = null;
            var schemeSep = entry.IndexOf("://", StringComparison.Ordinal);
            if (schemeSep > 0)
            {
                scheme = entry[..schemeSep];
                entry = entry[(schemeSep + 3)..];
            }

            // 去除路径尾部（如 *.example.com/*）
            var slash = entry.IndexOf('/');
            if (slash >= 0)
                entry = entry[..slash];

            if (entry.Length == 0)
                return false;

            bool includesPort;
            if (entry.StartsWith('['))
            {
                var closeBracket = entry.IndexOf(']');
                if (closeBracket <= 1)
                    return false;

                var hostPart = entry[1..closeBracket];
                var remainder = entry[(closeBracket + 1)..];
                if (remainder.Length == 0)
                {
                    entry = hostPart;
                    includesPort = false;
                }
                else if (remainder.StartsWith(':')
                    && remainder.Length > 1
                    && remainder[1..].All(ch => char.IsDigit(ch) || ch is '*' or '?'))
                {
                    entry = $"[{hostPart}]{remainder}";
                    includesPort = true;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                includesPort = entry.LastIndexOf(':') is > 0 and var colon
                    && entry.IndexOf(':') == colon
                    && entry[(colon + 1)..].All(ch => char.IsDigit(ch) || ch is '*' or '?');
            }

            var escaped = Regex.Escape(entry)
                .Replace(@"\*", ".*", StringComparison.Ordinal)
                .Replace(@"\?", ".", StringComparison.Ordinal);

            var regex = new Regex(
                $"^{escaped}$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(200));

            pattern = new BypassPattern(scheme, includesPort, regex);
            return true;
        }

        public bool IsMatch(string host, string hostWithPort, string scheme)
        {
            if (schemeFilter is not null
                && !string.Equals(schemeFilter, scheme, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                return regex.IsMatch(includesPort ? hostWithPort : host);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }
}
