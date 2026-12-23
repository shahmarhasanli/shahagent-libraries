using System.Text.RegularExpressions;

namespace ShahAgent.Agents;

/// <summary>
/// Checks links in an AI reply before it reaches the user. A link is trusted only when its host
/// (or a parent domain) came from somewhere the business controls: its own prompt and instructions,
/// its company website, a tool result from this run (payment or file links), the user's own
/// messages, or the configured allow-list. Anything else is treated as a possible prompt-injection
/// link and the reply is held for a human.
/// </summary>
public static partial class AiReplyLinkGuard
{
    /// <summary>Common TLDs. A bare domain with no scheme, "www." or path counts as a link only with one of these.</summary>
    private static readonly HashSet<string> BareDomainTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "net", "org", "info", "biz", "io", "co", "me", "app", "dev", "xyz", "online", "site", "store",
        "shop", "link", "click", "top", "live", "pro", "page", "website", "email", "support", "tech", "cloud",
        "az", "tr", "ru", "ua", "ge", "kz", "uz", "by", "am", "ir", "uk", "de", "fr", "it", "es", "nl", "pl",
        "us", "eu", "cn", "ly", "to", "gl", "cc", "tk", "ml", "ga", "cf", "gq", "su", "ws", "pw",
    };

    public enum GuardMode
    {
        Enforce,
        LogOnly,
        Off,
    }

    public static GuardMode ParseMode(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "off" or "disabled" or "false" => GuardMode.Off,
            "log" or "logonly" or "report" => GuardMode.LogOnly,
            _ => GuardMode.Enforce,
        };

    /// <summary>Hosts of every link-like token in the text, lower-case, without "www.".</summary>
    public static IReadOnlyList<string> FindHosts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var hosts = new List<string>();
        foreach (Match match in LinkPattern().Matches(text))
        {
            if (IsLink(match) && TryGetHost(match.Value, out var host) && !hosts.Contains(host))
            {
                hosts.Add(host);
            }
        }

        return hosts;
    }

    /// <summary>
    /// The text with every link replaced by "…". Used for the live preview website visitors see, which
    /// is shown before the reply is checked; the saved reply shows the real links once they pass.
    /// </summary>
    public static string MaskLinks(string? text)
        => string.IsNullOrEmpty(text) ? string.Empty : LinkPattern().Replace(text, match => IsLink(match) ? "…" : match.Value);

    private static bool IsLink(Match match)
    {
        if (!match.Groups["bare"].Success)
        {
            return true;
        }

        var value = match.Value;
        return BareDomainTlds.Contains(value[(value.LastIndexOf('.') + 1)..]);
    }

    /// <summary>Adds the host of a single URL or bare domain (for example a company website field).</summary>
    public static void AddHost(ISet<string> hosts, string? urlOrDomain)
    {
        if (!string.IsNullOrWhiteSpace(urlOrDomain) && TryGetHost(urlOrDomain.Trim(), out var host))
        {
            hosts.Add(host);
        }
    }

    public static void AddHostsFrom(ISet<string> hosts, string? text)
    {
        foreach (var host in FindHosts(text))
        {
            hosts.Add(host);
        }
    }

    /// <summary>Hosts in the reply that match no trusted host or parent domain of one.</summary>
    public static IReadOnlyList<string> FindUntrustedHosts(string? reply, IReadOnlySet<string> trustedHosts)
        => FindHosts(reply).Where(host => !IsTrusted(host, trustedHosts)).ToList();

    private static bool IsTrusted(string host, IReadOnlySet<string> trustedHosts)
    {
        // pay.example.com is trusted when example.com is; example.com is not trusted by pay.example.com.
        for (var candidate = host; ; )
        {
            if (trustedHosts.Contains(candidate))
            {
                return true;
            }

            var dot = candidate.IndexOf('.');
            if (dot < 0 || candidate.IndexOf('.', dot + 1) < 0)
            {
                return false;
            }

            candidate = candidate[(dot + 1)..];
        }
    }

    private static bool TryGetHost(string token, out string host)
    {
        host = string.Empty;
        var candidate = token.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '>', '"', '\'');
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !uri.Host.Contains('.'))
        {
            return false;
        }

        host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        return host.Length > 0;
    }

    // Scheme URLs, "www." links, domains followed by a path (example.com/pay), and bare domains
    // (example.com, also inside an email address). Bare domains only count with a common TLD (see
    // IsLink), so "file.pdf", "Node.js" or "v1.2" are not links.
    [GeneratedRegex(
        @"(?:[a-z][a-z0-9+.\-]*://[^\s<>""'`]+)|(?:\bwww\.[^\s<>""'`]+)|(?:\b(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}/[^\s<>""'`]*)|(?<bare>\b(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}(?![a-z0-9\-])(?!\.[a-z0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();
}
