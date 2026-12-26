using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care;

/// <summary>
/// For tests only: the real windows are 1 minute and 1 hour, which a test cannot wait for. The built-in limiter
/// cannot take a TimeProvider, so a test replaces this service with a short window (for example 1 second).
/// </summary>
public sealed record RateLimitWindowOverride(TimeSpan? Window);

/// <summary>
/// The built-in ASP.NET Core rate limiter, one global limiter that decides per request which rule applies:
/// login and signup by client IP, other calls with a valid token by caregiver id (JWT sub). Everything else is not limited.
/// The counters live in this process only (one Care instance, see docs/hardening-plan.md).
/// </summary>
public static class RateLimitingSetup
{
    private const string PolicyItem = "ratelimit.policy";

    /// <summary>One rule: which bucket (key), how many requests and per how long.</summary>
    public sealed record Rule(string Policy, string Key, int Limit, TimeSpan Window);

    public static void AddCareRateLimiting(this IServiceCollection services)
    {
        services.AddSingleton(new RateLimitWindowOverride(null));
        // The numbers are checked once, in Program.cs while the host is built (see the note there), not a second time here.
        services.AddOptions<RateLimitingOptions>().BindConfiguration(RateLimitingOptions.SectionName);

        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitingOptions>, RateLimitWindowOverride>((options, limits, windows) =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                {
                    var rule = Classify(context, limits.Value, windows.Window);
                    if (rule is null) return RateLimitPartition.GetNoLimiter("none");
                    context.Items[PolicyItem] = rule.Policy;
                    return RateLimitPartition.GetFixedWindowLimiter(rule.Key, _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rule.Limit,
                        Window = rule.Window,
                        QueueLimit = 0, // a request over the limit is refused at once, never queued
                        AutoReplenishment = true,
                    });
                });
                options.OnRejected = WriteTooManyRequestsAsync;
            });
    }

    /// <summary>Decides which rule applies to a request, or null when it is not limited (limit 0, health, unauthenticated).</summary>
    public static Rule? Classify(HttpContext context, RateLimitingOptions limits, TimeSpan? windowOverride = null)
    {
        var path = context.Request.Path;
        var method = context.Request.Method;

        // StartsWithSegments ignores letter case (with the comparison given) and a trailing slash, which the router
        // also accepts: "/auth/login/" and "/AUTH/LOGIN" reach the same endpoint, so they must share the same limit.
        if (HttpMethods.IsPost(method) && path.StartsWithSegments("/auth/login", StringComparison.OrdinalIgnoreCase))
            return Make("login", "login:" + ClientKey(context.Connection.RemoteIpAddress), limits.Login.PerMinute, TimeSpan.FromMinutes(1), windowOverride);
        if (HttpMethods.IsPost(method) && path.StartsWithSegments("/auth/signup", StringComparison.OrdinalIgnoreCase))
            return Make("signup", "signup:" + ClientKey(context.Connection.RemoteIpAddress), limits.Signup.PerHour, TimeSpan.FromHours(1), windowOverride);

        if (path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)) return null;

        // Only calls with a valid token are limited here: without a token the endpoint answers 401 anyway.
        var caregiverId = context.User.Identity?.IsAuthenticated == true ? context.User.FindFirstValue("sub") : null;
        if (string.IsNullOrEmpty(caregiverId)) return null;

        if (HttpMethods.IsGet(method))
            return Make("reads", "reads:" + caregiverId, limits.Reads.PerMinute, TimeSpan.FromMinutes(1), windowOverride);
        if (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method))
            return Make("writes", "writes:" + caregiverId, limits.Writes.PerMinute, TimeSpan.FromMinutes(1), windowOverride);
        return null;
    }

    private static Rule? Make(string policy, string key, int limit, TimeSpan window, TimeSpan? windowOverride) =>
        limit <= 0 ? null : new Rule(policy, key, limit, windowOverride ?? window);

    /// <summary>
    /// The bucket name for a client address (after UseForwardedHeaders it is the real client when the proxy is known).
    /// An IPv4 address mapped into IPv6 (::ffff:1.2.3.4) is the same client as plain 1.2.3.4. A real IPv6 client usually owns a
    /// whole /64 network, so we key on the first 64 bits: otherwise one client could change the last bits and get endless buckets.
    /// No address (never in production) = one shared bucket.
    /// </summary>
    public static string ClientKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8); // keep the first 8 bytes (64 bits), zero the rest
        return new IPAddress(bytes) + "/64";
    }

    // The usual Care error shape { error }. The text is fixed: it never repeats anything the caller sent.
    private static async ValueTask WriteTooManyRequestsAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        var http = rejected.HttpContext;
        var retryAfter = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1);
        var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));

        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Policy name only: never the email, the address or the caregiver id.
        var policy = http.Items.TryGetValue(PolicyItem, out var name) ? name as string : null;
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DawaiSehat.Care.RateLimiting")
            .LogInformation("Rate limit hit for policy {Policy}", policy ?? "unknown");

        await http.Response.WriteAsJsonAsync(new { error = "Too many requests. Please wait a moment and try again." }, cancellationToken);
    }
}
