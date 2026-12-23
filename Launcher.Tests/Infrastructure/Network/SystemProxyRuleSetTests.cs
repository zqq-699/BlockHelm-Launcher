/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using Launcher.Infrastructure.Network;

namespace Launcher.Tests.Infrastructure.Network;

public sealed class SystemProxyRuleSetTests
{
    [Fact]
    public void EnvironmentProxyTakesPrecedenceOverWindowsManualProxyAndHonorsNoProxy()
    {
        var config = new SystemProxyConfiguration(
            EnvironmentHttpProxy: "http://user:s3cr3t@127.0.0.1:8080",
            EnvironmentHttpsProxy: "http://127.0.0.1:8443",
            EnvironmentAllProxy: "socks5://127.0.0.1:1080",
            EnvironmentNoProxy: "localhost, .internal.local, exact.test:8443",
            AutoDetect: true,
            AutoConfigUrl: "http://127.0.0.1:7890/pac",
            ManualProxy: "127.0.0.1:7890",
            ManualBypass: null);

        var rules = new SystemProxyRuleSet(config);

        Assert.True(rules.UsesEnvironmentProxy);
        Assert.False(rules.UsesManualProxy);
        Assert.False(rules.UsesPac);

        var httpProxy = rules.ResolveStaticProxy(new Uri("http://example.com/"));
        Assert.Equal(new Uri("http://127.0.0.1:8080/"), httpProxy?.Uri);
        Assert.Equal("user", httpProxy?.Credentials?.UserName);
        Assert.Equal("s3cr3t", httpProxy?.Credentials?.Password);

        var httpsProxy = rules.ResolveStaticProxy(new Uri("https://api.minecraftservices.com/"));
        Assert.Equal(new Uri("http://127.0.0.1:8443/"), httpsProxy?.Uri);

        Assert.True(rules.IsStaticBypassed(new Uri("http://localhost:8080/")));
        Assert.True(rules.IsStaticBypassed(new Uri("https://sub.internal.local/")));
        Assert.True(rules.IsStaticBypassed(new Uri("https://exact.test:8443/")));
        Assert.False(rules.IsStaticBypassed(new Uri("https://exact.test:9443/")));

        var summary = config.CreateSafeDiagnosticSummary();
        Assert.DoesNotContain("s3cr3t", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("user", summary, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:8080", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentAllProxyActsAsFallbackAndStarNoProxyBypassesAll()
    {
        var fallbackRules = new SystemProxyRuleSet(new SystemProxyConfiguration(
            EnvironmentHttpProxy: null,
            EnvironmentHttpsProxy: null,
            EnvironmentAllProxy: "socks5h://127.0.0.1:1080",
            EnvironmentNoProxy: null,
            AutoDetect: false,
            AutoConfigUrl: null,
            ManualProxy: null,
            ManualBypass: null));

        Assert.Equal(
            new Uri("socks5://127.0.0.1:1080/"),
            fallbackRules.ResolveStaticProxy(new Uri("https://login.microsoftonline.com/"))?.Uri);

        var bypassAllRules = new SystemProxyRuleSet(new SystemProxyConfiguration(
            EnvironmentHttpProxy: "http://127.0.0.1:7890",
            EnvironmentHttpsProxy: "http://127.0.0.1:7890",
            EnvironmentAllProxy: null,
            EnvironmentNoProxy: "*",
            AutoDetect: false,
            AutoConfigUrl: null,
            ManualProxy: null,
            ManualBypass: null));

        Assert.True(bypassAllRules.IsStaticBypassed(new Uri("https://api.minecraftservices.com/")));
        Assert.Null(bypassAllRules.ResolveStaticProxy(new Uri("https://api.minecraftservices.com/")));
    }

    [Theory]
    [InlineData(null, "https://api.minecraftservices.com/", null)]
    [InlineData("127.0.0.1:7890", "https://api.minecraftservices.com/", "http://127.0.0.1:7890/")]
    [InlineData("127.0.0.1:7890", "http://example.com/", "http://127.0.0.1:7890/")]
    [InlineData("http=127.0.0.1:7890;https=127.0.0.1:7891;socks=127.0.0.1:1080", "http://example.com/", "http://127.0.0.1:7890/")]
    [InlineData("http=127.0.0.1:7890;https=127.0.0.1:7891;socks=127.0.0.1:1080", "https://api.minecraftservices.com/", "http://127.0.0.1:7891/")]
    [InlineData("socks=127.0.0.1:1080", "https://api.minecraftservices.com/", "socks5://127.0.0.1:1080/")]
    [InlineData("socks5://127.0.0.1:10808", "https://api.minecraftservices.com/", "socks5://127.0.0.1:10808/")]
    public void ManualProxyParsesSinglePerSchemeAndSocksFormats(
        string? manualProxy,
        string targetUrl,
        string? expectedProxyUrl)
    {
        var rules = new SystemProxyRuleSet(new SystemProxyConfiguration(
            EnvironmentHttpProxy: null,
            EnvironmentHttpsProxy: null,
            EnvironmentAllProxy: null,
            EnvironmentNoProxy: null,
            AutoDetect: false,
            AutoConfigUrl: null,
            ManualProxy: manualProxy,
            ManualBypass: null));

        var resolved = rules.ResolveStaticProxy(new Uri(targetUrl));
        Assert.Equal(expectedProxyUrl is null ? null : new Uri(expectedProxyUrl), resolved?.Uri);
    }

    [Theory]
    [InlineData("<local>", "http://localhost:8080/", true)]
    [InlineData("<local>", "http://intranet/", true)]
    [InlineData("<local>", "http://127.0.0.1:8080/", true)]
    [InlineData("<local>", "http://[::1]:8080/", true)]
    [InlineData("<local>", "https://api.minecraftservices.com/", false)]
    [InlineData("localhost;127.*;10.*;*.local;*.lan:8080", "http://127.0.0.5/", true)]
    [InlineData("localhost;127.*;10.*;*.local;*.lan:8080", "http://10.0.1.2/", true)]
    [InlineData("localhost;127.*;10.*;*.local;*.lan:8080", "https://service.local/", true)]
    [InlineData("localhost;127.*;10.*;*.local;*.lan:8080", "http://box.lan:8080/", true)]
    [InlineData("localhost;127.*;10.*;*.local;*.lan:8080", "http://box.lan:9090/", false)]
    [InlineData("localhost;127.*;10.*;*.local;*.lan:8080", "https://login.microsoftonline.com/", false)]
    public void ManualBypassEvaluatesLocalAndWildcardRules(
        string bypass,
        string targetUrl,
        bool expectedBypassed)
    {
        var rules = new SystemProxyRuleSet(new SystemProxyConfiguration(
            EnvironmentHttpProxy: null,
            EnvironmentHttpsProxy: null,
            EnvironmentAllProxy: null,
            EnvironmentNoProxy: null,
            AutoDetect: false,
            AutoConfigUrl: null,
            ManualProxy: "127.0.0.1:7890",
            ManualBypass: bypass));

        Assert.Equal(expectedBypassed, rules.IsStaticBypassed(new Uri(targetUrl)));
    }

    [Theory]
    [InlineData("PROXY 127.0.0.1:7890; DIRECT", "https", "http://127.0.0.1:7890/")]
    [InlineData("SOCKS5 127.0.0.1:10808; DIRECT", "https", "socks5://127.0.0.1:10808/")]
    [InlineData("DIRECT", "https", null)]
    [InlineData("http=127.0.0.1:7890;https=127.0.0.1:7891", "https", "http://127.0.0.1:7891/")]
    [InlineData("http=127.0.0.1:7890;https=127.0.0.1:7891", "http", "http://127.0.0.1:7890/")]
    public void WinHttpProxyListParsingHandlesPacAndDirectEntries(
        string proxyList,
        string scheme,
        string? expectedProxyUrl)
    {
        var parsed = SystemProxyRuleSet.ParseWinHttpProxyList(proxyList, scheme);
        Assert.Equal(expectedProxyUrl is null ? null : new Uri(expectedProxyUrl), parsed);
    }

    [Fact]
    public void EdgeCasesHandleIpv6PortBypassWhitespaceManualProxyPasswordWithEqualsAndIpv6Summary()
    {
        // 1. 带端口的 IPv6 Bypass 规则
        var ipv6BypassRules = new SystemProxyRuleSet(new SystemProxyConfiguration(
            null, null, null, null, false, null,
            ManualProxy: "127.0.0.1:7890",
            ManualBypass: "[::1]:8080;[fe80::1]"));

        Assert.True(ipv6BypassRules.IsStaticBypassed(new Uri("http://[::1]:8080/")));
        Assert.False(ipv6BypassRules.IsStaticBypassed(new Uri("http://[::1]:9090/")));
        Assert.True(ipv6BypassRules.IsStaticBypassed(new Uri("https://[fe80::1]:443/")));

        // 2. 空白/制表符分隔的 WinINet 分协议手动代理串
        var whitespaceRules = new SystemProxyRuleSet(new SystemProxyConfiguration(
            null, null, null, null, false, null,
            ManualProxy: "http=127.0.0.1:7890 https=127.0.0.1:7891\tsocks=127.0.0.1:1080",
            ManualBypass: null));

        Assert.Equal(new Uri("http://127.0.0.1:7890/"), whitespaceRules.ResolveStaticProxy(new Uri("http://example.com/"))?.Uri);
        Assert.Equal(new Uri("http://127.0.0.1:7891/"), whitespaceRules.ResolveStaticProxy(new Uri("https://example.com/"))?.Uri);

        // 3. 单代理 URI 密码含 '=' 不被误判为分协议格式
        var passwordWithEqualsConfig = new SystemProxyConfiguration(
            null, null, null, null, false, null,
            ManualProxy: "http://alice:a=b=c@127.0.0.1:7890",
            ManualBypass: null);
        var passwordWithEqualsRules = new SystemProxyRuleSet(passwordWithEqualsConfig);
        var resolved = passwordWithEqualsRules.ResolveStaticProxy(new Uri("https://api.minecraftservices.com/"));

        Assert.Equal(new Uri("http://127.0.0.1:7890/"), resolved?.Uri);
        Assert.Equal("alice", resolved?.Credentials?.UserName);
        Assert.Equal("a=b=c", resolved?.Credentials?.Password);
        var safeManualSummary = passwordWithEqualsConfig.CreateSafeDiagnosticSummary();
        Assert.DoesNotContain("a=b=c", safeManualSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", safeManualSummary, StringComparison.Ordinal);

        // 4. IPv6 代理主机的脱敏日志摘要补齐方括号
        var ipv6ProxyConfig = new SystemProxyConfiguration(
            EnvironmentHttpProxy: "http://user:pass@[::1]:7890",
            EnvironmentHttpsProxy: null,
            EnvironmentAllProxy: null,
            EnvironmentNoProxy: null,
            AutoDetect: false,
            AutoConfigUrl: null,
            ManualProxy: null,
            ManualBypass: null);
        var ipv6EnvSummary = ipv6ProxyConfig.CreateSafeDiagnosticSummary();
        Assert.Contains("http://[::1]:7890", ipv6EnvSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("pass", ipv6EnvSummary, StringComparison.Ordinal);

        var ipv6ManualConfig = new SystemProxyConfiguration(
            null, null, null, null, false, null,
            ManualProxy: "[::1]:7890",
            ManualBypass: null);
        Assert.Contains("http://[::1]:7890", ipv6ManualConfig.CreateSafeDiagnosticSummary(), StringComparison.Ordinal);
    }
}
