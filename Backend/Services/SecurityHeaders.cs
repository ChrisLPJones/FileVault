namespace Backend.Services;

// Security headers on every API response (the frontend's are set by nginx, see Frontend/nginx/).
public static class SecurityHeaders
{
    // The API only serves JSON and files, never pages that load anything: nothing may run or
    // embed it. Swagger UI is a real page, so it only gets the framing rule.
    private const string ApiPolicy = "default-src 'none'; frame-ancestors 'none'";
    private const string SwaggerPolicy = "frame-ancestors 'none'";

    // The share page downloads through a hidden iframe, and WebKit applies the framing rules to the
    // attachment too, so that one response may be framed by the configured frontends
    private const string ShareDownloadItem = "ShareDownload";

    public static void AllowDownloadInFrontendFrame(this HttpContext context) => context.Items[ShareDownloadItem] = true;

    // Only the origins in Cors:AllowedOrigins (never the request's Origin), reduced to
    // scheme://host[:port] so nothing else can get into the header
    private static string[] FrontendOrigins(HttpContext context) =>
        (context.RequestServices.GetRequiredService<IConfiguration>().GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
        .Select(origin => Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetLeftPart(UriPartial.Authority) : null)
        .OfType<string>()
        .Where(origin => origin.IndexOfAny([';', ',', ' ', '*']) < 0)
        .ToArray();

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                // Checked now, as the response starts: an error answer of the same route keeps the
                // strict headers (the share page relies on the frame failing to show its message)
                if (context.Items.ContainsKey(ShareDownloadItem) && context.Response.StatusCode == StatusCodes.Status200OK &&
                    headers.ContentDisposition.ToString().StartsWith("attachment", StringComparison.Ordinal) &&
                    FrontendOrigins(context) is { Length: > 0 } origins)
                {
                    headers.ContentSecurityPolicy = $"default-src 'none'; frame-ancestors {string.Join(' ', origins)}";
                }
                else
                {
                    headers.XFrameOptions = "DENY";
                    headers.ContentSecurityPolicy =
                        context.Request.Path.StartsWithSegments("/swagger") ? SwaggerPolicy : ApiPolicy;
                }

                // Account and auth responses (tokens, profile, sessions, 2FA secrets) must never be
                // cached. Endpoints that set their own caching (e.g. the avatar) keep it.
                if (context.Request.Path.StartsWithSegments("/user") && string.IsNullOrEmpty(headers.CacheControl))
                    headers.CacheControl = "no-store";

                return Task.CompletedTask;
            });

            return next(context);
        });
}
