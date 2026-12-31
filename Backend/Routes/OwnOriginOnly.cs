using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Backend.Routes
{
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
                return IsAllowed(http.Request, configured)
                    ? await next(context)
                    : Results.Json(new { error = "This request came from a site that isn't allowed" }, statusCode: 403);
            });

        public static bool IsAllowed(HttpRequest request, string[]? configured)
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

            if (configured.Any(entry => Uri.TryCreate(entry, UriKind.Absolute, out var allowed) &&
                    Uri.Compare(origin, allowed, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0))
                return true;

            // The host the request was addressed to, or the one a proxy says it was. The scheme isn't
            // compared: a TLS proxy may pass the request on as plain HTTP.
            var forwarded = request.Headers["X-Forwarded-Host"].ToString().Split(',')[0].Trim();
            return SameHost(origin, request.Host) || (forwarded.Length > 0 && SameHost(origin, new HostString(forwarded)));
        }

        // A Host header without a port may have had it dropped by a proxy (nginx's $host does), so
        // only the name is compared then
        private static bool SameHost(Uri origin, HostString host) =>
            host.HasValue && string.Equals(origin.Host, host.Host, StringComparison.OrdinalIgnoreCase) &&
            (host.Port == null || origin.Port == host.Port);
    }
}
