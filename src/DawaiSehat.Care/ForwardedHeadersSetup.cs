using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace DawaiSehat.Care;

/// <summary>
/// Behind a load balancer every request comes from the balancer's address. X-Forwarded-For carries the real client address,
/// but only a proxy we know may be believed: anyone else could send a new fake address with every request and never be limited.
/// Settings: ForwardedHeaders:KnownProxies (addresses) and ForwardedHeaders:KnownNetworks (CIDR, for example 10.0.0.0/16).
/// Both empty (the default) = trust nobody and the middleware is not added at all.
/// WHY not add it with empty lists: ASP.NET Core then trusts EVERY sender (an empty list means "no check"), which is the opposite.
/// </summary>
public static class ForwardedHeadersSetup
{
    private const string ProxiesSetting = "ForwardedHeaders:KnownProxies";
    private const string NetworksSetting = "ForwardedHeaders:KnownNetworks";

    public static bool IsConfigured(IConfiguration configuration) =>
        Read(configuration, ProxiesSetting).Length + Read(configuration, NetworksSetting).Length > 0;

    /// <summary>Builds the options from the configuration. Throws a clear message for an address that cannot be read.</summary>
    public static ForwardedHeadersOptions BuildOptions(IConfiguration configuration)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor, // only the client address; nothing else is changed
            ForwardLimit = 1, // believe only the entry added by our own proxy, never entries a client put in front
        };
        // The defaults trust loopback; we start from an empty list so only the configured proxies count.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var proxy in Read(configuration, ProxiesSetting))
        {
            if (!IPAddress.TryParse(proxy, out var address))
                throw new InvalidOperationException($"{ProxiesSetting} contains a value that is not an IP address.");
            options.KnownProxies.Add(address);
        }
        foreach (var network in Read(configuration, NetworksSetting))
        {
            if (!System.Net.IPNetwork.TryParse(network, out var parsed))
                throw new InvalidOperationException($"{NetworksSetting} contains a value that is not a network like 10.0.0.0/16.");
            options.KnownIPNetworks.Add(parsed);
        }
        return options;
    }

    private static string[] Read(IConfiguration configuration, string setting) =>
        (configuration.GetSection(setting).Get<string[]>() ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToArray();
}
