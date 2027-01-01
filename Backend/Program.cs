using Backend.Routes;
using Backend.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Text;
using System.Threading.RateLimiting;

namespace Backend
{
    public partial class Program
    {
        private static void Main(string[] args)
        {
            try
            {
                Run(args);
            }
            // A setting or database state this app refuses to start on is explained in one line. Only
            // when the app itself is the program (tests want the exception), and only for refusals thrown
            // by this app's own code, so that any other failure keeps its stack trace.
            catch (InvalidOperationException ex) when (
                System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly &&
                ex.TargetSite?.DeclaringType?.Assembly == typeof(Program).Assembly)
            {
                Console.Error.WriteLine($"FileVault did not start: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }

        private static void Run(string[] args)
        {
            // Operator command, run instead of the web app: dotnet Backend.dll rotate-master-key [options]
            if (args is ["rotate-master-key", ..])
            {
                Environment.ExitCode = MasterKeyCommand.Run(args[1..]);
                return;
            }

            if (args is ["check-paths", ..])
            {
                Environment.ExitCode = PathCheckCommand.Run(args[1..]);
                return;
            }

            var builder = WebApplication.CreateBuilder(args);
            var jwtConfig = builder.Configuration.GetSection("Jwt");

            // Secrets are not stored in appsettings.json; fail fast with a clear message if they're missing
            var jwtKey = jwtConfig["Key"];
            if (string.IsNullOrWhiteSpace(jwtKey) || Encoding.UTF8.GetByteCount(jwtKey) < 32)
                throw new InvalidOperationException(
                    "Jwt:Key must be set to at least 32 bytes. Copy appsettings.Development.example.json " +
                    "to appsettings.Development.json, or set the Jwt__Key environment variable.");

            if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("DefaultConnection")))
                throw new InvalidOperationException(
                    "ConnectionStrings:DefaultConnection is not set. Copy appsettings.Development.example.json " +
                    "to appsettings.Development.json, or set the ConnectionStrings__DefaultConnection environment variable.");

            var parsedKey = FileEncryption.ParseMasterKey(builder.Configuration["Encryption:MasterKey"]);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(parsedKey); // only checked here
            if (parsedKey == null)
                throw new InvalidOperationException(
                    "Encryption:MasterKey must be a base64-encoded 32-byte key (e.g. openssl rand -base64 32). " +
                    "Set it in appsettings.Development.json or the Encryption__MasterKey environment variable. " +
                    "Keep it safe: stored files can't be decrypted without it.");

            // Request bodies are small unless the route says otherwise (uploads, upload chunks, profile
            // pictures and lists of IDs; see RequestLimits). The server answers 413 to a larger one.
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = RequestLimits.DefaultBodyBytes);
            builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(form =>
                form.MultipartBodyLengthLimit = RequestLimits.MaxUploadRequestBytes(builder.Configuration));

            // Inject Services
            builder.Services.AddCors(options => {
                options.AddPolicy("AllowFrontend", policy =>
                {
                    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
                    policy.WithOrigins(origins is { Length: > 0 } ? origins : ["http://localhost:5173"])
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials(); // the refresh token cookie
                    });
                    });

            // Per-IP limits on endpoints that check passwords or issue tokens.
            // Limits are read per request so they can be changed in config (and in tests).
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.OnRejected = async (context, ct) =>
                {
                    // One security line per rejection (the user is the email claim of a signed-in request)
                    SecurityEventLog.TryLog(SecurityEvent.RateLimited, context.HttpContext);

                    // A long window (the hourly sign-up limit) mustn't promise a minute
                    var longWait = false;
                    if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    {
                        context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString();
                        longWait = retryAfter.TotalSeconds > 120;
                    }

                    await context.HttpContext.Response.WriteAsJsonAsync(
                        new { error = longWait ? "Too many attempts. Please try again later." : "Too many attempts. Please wait a minute and try again." }, ct);
                };

                foreach (var (policy, defaultLimit) in new[] { ("auth", 10), ("refresh", 60), ("two-factor", 10) })
                {
                    options.AddPolicy(policy, http =>
                    {
                        var config = http.RequestServices.GetRequiredService<IConfiguration>();
                        var permitLimit = config.GetValue($"RateLimiting:{policy}:PermitLimit", defaultLimit);
                        var window = TimeSpan.FromSeconds(config.GetValue($"RateLimiting:{policy}:WindowSeconds", 60));

                        return RateLimitPartition.GetFixedWindowLimiter(
                            ClientIpKey.From(http.Connection.RemoteIpAddress),
                            _ => new FixedWindowRateLimiterOptions { PermitLimit = permitLimit, Window = window });
                    });
                }

                // Sign-ups. Hosted: 5 per hour per IP by default (RateLimiting:signup:*). Self-hosted keeps
                // the login limits (RateLimiting:auth:*), but in a bucket of its own.
                options.AddPolicy("signup", http =>
                {
                    var config = http.RequestServices.GetRequiredService<IConfiguration>();
                    var hosted = http.RequestServices.GetRequiredService<HostedOptions>();
                    var policy = hosted.IsHosted ? "signup" : "auth";
                    var permitLimit = config.GetValue($"RateLimiting:{policy}:PermitLimit", hosted.IsHosted ? 5 : 10);
                    var window = TimeSpan.FromSeconds(config.GetValue($"RateLimiting:{policy}:WindowSeconds", hosted.IsHosted ? 3600 : 60));
                    // Values of 0 or less are refused at start-up (SignupRateLimit.Validate)

                    return RateLimitPartition.GetFixedWindowLimiter(
                        ClientIpKey.From(http.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = permitLimit, Window = window });
                });
            });
            // Public share links: viewing, and password attempts/downloads
            builder.Services.AddFixedWindowRateLimits(("share", 60), ("share-download", 20));
            // GET /site (public, read by the sign-in, sign-up and privacy pages)
            builder.Services.AddFixedWindowRateLimits(("site", 120));
            // Endpoints that send email (forgot password, resend verification)
            builder.Services.AddFixedWindowRateLimits(("email", 5));
            // OpenAPI document (/swagger/v1/swagger.json) and interactive docs (/swagger)
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(options =>
            {
                options.SwaggerDoc("v1", new OpenApiInfo
                {
                    Title = "FileVault API",
                    Version = "v1",
                    Description =
                        "Encrypted file storage API. Log in with POST /user/login, then click Authorize and " +
                        "paste the returned access token. The refresh token is an httpOnly cookie, so " +
                        "/user/refresh and /user/logout only work from a browser on the frontend's origin."
                });

                options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    In = ParameterLocation.Header,
                    Description = "Access token from POST /user/login (valid for 15 minutes)"
                });
                options.OperationFilter<BearerAuthOperationFilter>();
                options.OperationFilter<MultipartUploadOperationFilter>();
            });

            builder.Services.AddSingleton<FileEncryption>();
            builder.Services.AddSingleton<DatabaseHealth>();
            builder.Services.AddScoped<FileServices>();
            // Read from config when first needed (and forced below at start-up), so a bad setting stops the API
            builder.Services.AddSingleton<DiskSpace>();
            builder.Services.AddScoped<AvatarService>();
            builder.Services.AddSingleton<ThumbnailService>();
            builder.Services.AddScoped<DatabaseServices>();
            builder.Services.AddScoped<AuthServices>();
            builder.Services.AddScoped<ShareService>();
            builder.Services.AddScoped<TrashService>();
            builder.Services.AddScoped<OtherAccountCheck>();
            builder.Services.AddScoped<ChunkedUploadService>();
            builder.Services.AddScoped<AccountDeletionService>();
            // Read from config when first needed (and forced below at start-up), so a bad FILEVAULT_MODE stops the API
            builder.Services.AddSingleton(sp => HostedOptions.From(sp.GetRequiredService<IConfiguration>()));
            builder.Services.AddSingleton<RemovalTracker>();
            builder.Services.AddScoped<InactiveAccountService>();
            builder.Services.AddMemoryCache();
            builder.Services.AddSingleton<AccessTokenGate>();
            builder.Services.AddSingleton<SecurityEventLog>();
            builder.Services.AddSingleton<FailureThrottle>();
            builder.Services.AddSingleton<RememberedBrowser>();
            builder.Services.AddSingleton<ShareZipLimiter>();
            builder.Services.AddSingleton<UserZipLimiter>();
            builder.Services.AddSingleton<UserCopyLimiter>();
            builder.Services.AddSingleton<UserRestoreLimiter>();
            builder.Services.AddSingleton<ListingSlots>();
            builder.Services.AddSingleton<ShareListingSlots>();
            builder.Services.AddSingleton<ShareVisitorSlots>();
            builder.Services.AddSingleton<OriginRefusalLog>();
            // First: it must finish (or stop the start) before requests are served and before the cleanup loop runs
            builder.Services.AddHostedService<MasterKeyGuard>();
            builder.Services.AddHostedService<StorageCleanupService>();
            builder.Services.AddHostedService<AdminBootstrapOnStartup>();
            builder.Services.AddEmail(builder.Configuration);
            builder.Services.AddSingleton<SecretProtector>();
            // Optional local City (DB-IP or MaxMind) and GeoLite2 Country databases for the admin page's login locations
            builder.Services.AddSingleton(sp => new GeoIpService(
                sp.GetRequiredService<IConfiguration>()["GeoIp:DatabasePath"],
                sp.GetRequiredService<ILogger<GeoIpService>>(),
                cityDatabasePath: sp.GetRequiredService<IConfiguration>()["GeoIp:CityDatabasePath"]));
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddScoped<TwoFactorService>();
            builder.Services.AddAuthorization();
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(option =>
                {
                    option.TokenValidationParameters = new TokenValidationParameters
                    {
                        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                        ValidIssuer = jwtConfig["Issuer"],
                        ValidAudience = jwtConfig["Audience"],
                        ValidateIssuerSigningKey = true,
                        ValidateLifetime = true,
                        ValidateIssuer = true,
                        ValidateAudience = true,
                        // Access tokens are short-lived; don't add the default 5 minutes of leeway
                        ClockSkew = TimeSpan.FromSeconds(30)
                    };

                    option.Events = new JwtBearerEvents
                    {
                        // A token with a good signature and expiry is still refused for a deleted user,
                        // or one whose password an administrator has set since it was issued
                        OnTokenValidated = async context =>
                        {
                            var services = context.HttpContext.RequestServices;
                            try
                            {
                                if (context.Principal == null ||
                                    !await services.GetRequiredService<AccessTokenGate>()
                                        .IsAcceptedAsync(context.Principal, services.GetRequiredService<DatabaseServices>()))
                                    context.Fail("The access token is no longer valid");
                            }
                            // (InvalidOperationException: no free connection in the pool)
                            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                            {
                                throw new DatabaseUnavailableException(ex);
                            }
                        },
                        OnChallenge = context =>
                        {
                            // Skip the default response
                            context.HandleResponse();

                            context.Response.StatusCode = 401;
                            context.Response.ContentType = "application/json";
                            var result = System.Text.Json.JsonSerializer.Serialize(new { error = "Invalid token" });

                            return context.Response.WriteAsync(result);
                        }
                    };
                });

            var app = builder.Build();

            // Fail fast on an unknown FILEVAULT_MODE
            var hostedOptions = app.Services.GetRequiredService<HostedOptions>();
            app.Logger.LogInformation("FileVault mode: {Mode}", hostedOptions.ModeName);
            SignupRateLimit.Validate(app.Configuration, hostedOptions.IsHosted);
            RequestLimits.Validate(app.Configuration);
            SignInDelays.Validate(app.Configuration);
            AccountEmailService.Validate(app.Configuration);
            foreach (var name in new[] { "signin-failures", "signin-known-failures", "2fa-failures", "2fa-known-failures" })
                if (app.Configuration.GetSection($"RateLimiting:{name}").Exists())
                    app.Logger.LogWarning("RateLimiting:{Name} is no longer used and is ignored: wrong passwords and codes at " +
                        "sign-in now make the next try wait (SignInDelay). See docs/DEPLOYMENT.md.", name);
            TrashService.RetentionDays(app.Configuration);
            var diskSpace = app.Services.GetRequiredService<DiskSpace>();
            if (diskSpace.MaxPercent > 0)
            {
                app.Logger.LogInformation("Uploads are refused once the storage drive is more than {Percent}% full (Storage:MaxDiskUsePercent; 0 turns this off)", diskSpace.MaxPercent);
                if (diskSpace.Read() is var (diskTotal, diskFree) && diskTotal - diskFree > DiskSpace.LimitBytes(diskTotal, diskSpace.MaxPercent))
                    app.Logger.LogWarning("The storage drive is already over {Percent}% full, so uploads are refused until space is freed. " +
                        "Free some space, or raise or turn off Storage:MaxDiskUsePercent (STORAGE_MAX_DISK_USE_PERCENT).", diskSpace.MaxPercent);
            }
            if (hostedOptions.IsHosted)
            {
                var signupLimit = $"{app.Configuration.GetValue("RateLimiting:signup:PermitLimit", 5)} per {app.Configuration.GetValue("RateLimiting:signup:WindowSeconds", 3600)} s per IP";
                app.Logger.LogInformation("Sign-up limits: {PerIp}; site-wide per hour {Hour}, per day {Day} (0 = off)",
                    signupLimit, hostedOptions.MaxSignupsPerHour, hostedOptions.MaxSignupsPerDay);
                if (!app.Configuration.GetValue("ForwardedHeaders:Enabled", false))
                    app.Logger.LogWarning("Hosted mode without ForwardedHeaders (BEHIND_HTTPS_PROXY=true): behind a reverse proxy every visitor shares the proxy's IP, " +
                        "so the per-IP sign-up limit becomes a site-wide limit. See docs/DEPLOYMENT.md.");
            }
            var emailSender = app.Services.GetRequiredService<IEmailSender>();
            EmailSetup.Validate(hostedOptions.IsHosted, emailSender, app.Configuration);
            if (emailSender is LogEmailSender && app.Environment.IsProduction())
                app.Logger.LogWarning("No SMTP server is configured (SMTP_HOST): email links (password reset, valid 1 hour; email confirmation, valid 24 hours) " +
                    "are written to the log, and anyone who can read the logs can use them. Set SMTP_* to send real emails.");

            if (!string.IsNullOrWhiteSpace(builder.Configuration["Encryption:NewMasterKey"]))
                app.Logger.LogWarning("Encryption:NewMasterKey (ENCRYPTION_MASTER_KEY_NEW) is set. Only the rotate-master-key command uses it; " +
                    "after a rotation, move it to ENCRYPTION_MASTER_KEY and remove it.");

            // Administrators are managed on the admin page now; the old setting does nothing
            var legacyAdminEmails = builder.Configuration.GetSection("Admin:Emails");
            if (legacyAdminEmails.Value is { Length: > 0 } || legacyAdminEmails.GetChildren().Any())
                app.Logger.LogWarning("Admin:Emails (ADMIN_EMAILS) is no longer used and is ignored. " +
                    "Without INITIAL_ADMIN_EMAIL the first account created is the administrator; with it set, " +
                    "that email's account becomes the administrator when confirmed. " +
                    "Administrators are managed on the admin page.");

            // Behind an HTTPS reverse proxy: take the client's IP and the original scheme from the
            // X-Forwarded-* headers (for rate limits, the sessions list and the Secure cookie flag).
            // Only turn this on when the API can't be reached except through the proxy. See docs/DEPLOYMENT.md.
            if (app.Configuration.GetValue("ForwardedHeaders:Enabled", false))
            {
                var forwarded = new ForwardedHeadersOptions
                {
                    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
                };
                // By default only loopback proxies are trusted; the proxy is usually another container
                forwarded.KnownIPNetworks.Clear();
                forwarded.KnownProxies.Clear();
                // (Empty entries: the compose files pass TRUSTED_PROXY through even when it isn't set)
                foreach (var proxy in app.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
                {
                    if (string.IsNullOrWhiteSpace(proxy))
                        continue;
                    if (!System.Net.IPAddress.TryParse(proxy.Trim(), out var address))
                        throw new InvalidOperationException(
                            $"ForwardedHeaders:KnownProxies (TRUSTED_PROXY) must be IP addresses, but one is \"{proxy}\".");
                    forwarded.KnownProxies.Add(address);
                }
                if (hostedOptions.IsHosted && forwarded.KnownProxies.Count == 0)
                    app.Logger.LogWarning("Hosted mode with ForwardedHeaders enabled but no ForwardedHeaders:KnownProxies: X-Forwarded-For is accepted from any sender, " +
                        "so anyone who can reach the API directly can fake their address and dodge the per-IP limits. Set KnownProxies to the proxy's address, " +
                        "or make sure the API can only be reached through the proxy. See docs/DEPLOYMENT.md.");
                app.UseForwardedHeaders(forwarded);
            }

            app.UseSecurityHeaders();
            app.UseCors("AllowFrontend");

            // Unexpected errors: log them and return a JSON 500 instead of an HTML page or stack trace.
            // (After UseCors so the browser can still read the error.)
            app.UseExceptionHandler(new ExceptionHandlerOptions
            {
                // An oversized body is the caller's mistake and is answered 413 below: the framework
                // shouldn't also log it as a failure. Everything else is still logged.
                SuppressDiagnosticsCallback = context => IsBodyTooLarge(context.Exception),
                ExceptionHandler = async context =>
                {
                    var feature = context.Features.Get<IExceptionHandlerFeature>();
                    var error = feature?.Error;
                    // The route's pattern, never the path: a path can hold a share link's token
                    var route = (feature?.Endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "(no route)";
                    if (error is AppLockTimeoutException or DatabaseUnavailableException)
                    {
                        app.Logger.LogError(error, "{Problem} on {Method} {Route}",
                            error is AppLockTimeoutException ? "Timed out" : "Database unavailable", context.Request.Method, route);
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.Headers.RetryAfter = "5";
                        await context.Response.WriteAsJsonAsync(new { error = "The server is busy. Please try again in a moment." });
                        return;
                    }
                    // Thrown while binding a body over its limit (in Development; otherwise the 413 is set directly)
                    if (IsBodyTooLarge(error))
                    {
                        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                        await context.Response.WriteAsJsonAsync(new { error = "The request is too large." });
                        return;
                    }
                    app.Logger.LogError(error, "Unhandled error on {Method} {Route}", context.Request.Method, route);

                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await context.Response.WriteAsJsonAsync(new { error = "An internal error has occurred" });
                }
            });

            // API docs only in Development, or when Swagger:Enabled is true (off by default in Docker)
            if (app.Environment.IsDevelopment() || app.Configuration.GetValue("Swagger:Enabled", false))
            {
                app.UseSwagger();
                app.UseSwaggerUI(options =>
                {
                    options.SwaggerEndpoint("/swagger/v1/swagger.json", "FileVault API v1");
                    options.DocumentTitle = "FileVault API";
                });
            }

            // Map Routes
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapFileRoutes();
            app.MapHealthCheckRoutes();
            app.MapSiteRoutes();
            app.MapAuthRoutes();
            app.MapThumbnailRoutes();
            app.MapFavouriteRoutes();
            app.MapAdminRoutes();
            app.MapShareRoutes();
            app.MapTrashRoutes();
            app.MapAccountEmailRoutes();
            app.MapEmailChangeRoutes();
            app.MapUploadRoutes();
            app.MapTwoFactorRoutes();
            app.MapSessionRoutes();

            // Create storage folder if !exists
            var _storageRoot = builder.Configuration.GetValue<string>("StorageRoot");
            Directory.CreateDirectory(_storageRoot ?? throw new InvalidOperationException("StorageRoot is not set."));

            // Start the web application
            app.Run();
        }

        private static bool IsBodyTooLarge(Exception? error) =>
            error is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge };
    }
}
