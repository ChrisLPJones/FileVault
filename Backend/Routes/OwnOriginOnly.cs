using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Backend.Routes
{
    // Says which origin was refused, so a wrong FRONTEND_URL is easy to spot. Anyone can cause a
    // refusal, so at most one line a minute, holding only characters that can't forge another.
    public sealed class OriginRefusalLog(ILogger<OriginRefusalLog> logger, TimeProvider time)
    {
        private const int MaxLength = 120;
        private readonly object _gate = new();
        private DateTimeOffset _next = DateTimeOffset.MinValue;

        public void Refused(string path, string origin)
        {
            lock (_gate)
            {
                var now = time.GetUtcNow();
                if (now < _next)
                    return;
                _next = now.AddMinutes(1);
            }
            logger.LogWarning("Refused {Path} from origin {Origin}: it is neither in Cors:AllowedOrigins (FRONTEND_URL) " +
                "nor the address the request was sent to (further refusals within a minute aren't logged)",
                Clean(path), Clean(origin));
        }

        public static string Clean(string text) => new(text.Take(MaxLength)
            .Select(c => char.IsAsciiLetterOrDigit(c) || "-._:/[]".Contains(c) ? c : '?').ToArray());
    }

    // For the endpoints that act on the refresh cookie alone (refresh, logout): refuses a browser
    // request from another site. Allowed: no Origin header (not a browser), an origin listed in
    // Cors:AllowedOrigins, or the address the request itself was sent to (the app and API served
    // together). With no origins listed, nothing is refused.
    public static class OwnOriginOnly
    {
        public static TBuilder RequireOwnOrigin<TBuilder>(this TBuilder endpoint) where TBuilder : IEndpointConventionBuilder =>
            endpoint.AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                var configured = http.RequestServices.GetRequiredService<IConfiguration>()
                    .GetSection("Cors:AllowedOrigins").Get<string[]>();
                if (IsAllowed(http.Request, configured))
                    return await next(context);

                http.RequestServices.GetRequiredService<OriginRefusalLog>()
                    .Refused(http.Request.Path, http.Request.Headers.Origin.ToString());
                return Results.Json(new { error = "This request came from a site that isn't allowed" }, statusCode: 403);
            });

        public static bool IsAllowed(HttpRequest request, string[]? configured)
        {
            try
            {
                return Matches(request, configured);
            }
            catch (Exception ex) when (ex is UriFormatException or ArgumentException) // an invalid host name
            {
                return false;
            }
        }

        private static bool Matches(HttpRequest request, string[]? configured)
        {
            var sent = request.Headers[HeaderNames.Origin];
            if (StringValues.IsNullOrEmpty(sent) || configured is not { Length: > 0 })
                return true;

            // The browser's own word that page and API share an origin (HTTPS and localhost only);
            // a page can't set it
            if (request.Headers["Sec-Fetch-Site"] == "same-origin")
                return true;

            if (!Uri.TryCreate(sent.ToString(), UriKind.Absolute, out var origin)) // includes "null"
                return false;

            // Host names in punycode form, as browsers send them, however the list spells them
            if (configured.Any(entry => Uri.TryCreate(entry, UriKind.Absolute, out var allowed) &&
                    origin.Scheme == allowed.Scheme && origin.Port == allowed.Port && SameName(origin, allowed)))
                return true;

            // The host the request was addressed to, or the one a proxy says it was. The scheme isn't
            // compared: a TLS proxy may pass the request on as plain HTTP.
            var forwarded = request.Headers["X-Forwarded-Host"].ToString().Split(',')[0].Trim();
            return SameHost(origin, request.Host) || (forwarded.Length > 0 && SameHost(origin, new HostString(forwarded)));
        }

        // A Host header without a port may have had it dropped by a proxy (nginx's $host does), so
        // only the name is compared then
        private static bool SameHost(Uri origin, HostString host) =>
            host.HasValue && Uri.TryCreate($"http://{host.Value}", UriKind.Absolute, out var address) &&
            SameName(origin, address) && (host.Port == null || origin.Port == host.Port);

        private static bool SameName(Uri one, Uri other) =>
            string.Equals(one.IdnHost, other.IdnHost, StringComparison.OrdinalIgnoreCase);
    }
}
