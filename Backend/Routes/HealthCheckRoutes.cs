using Backend.Models;
using Backend.Services;

namespace Backend.Routes
{
    public static class HealthCheckRoutes
    {
        public static void MapHealthCheckRoutes(this IEndpointRouteBuilder app)
        {
            // Health check endpoint to verify the API is running
            app.MapGet("/ping", () => Results.Ok(new { success = "Pong" }))
                .WithTags("Health")
                .WithSummary("Check the API is running")
                .Produces<SuccessResponse>();

            // For the sign-in page's banner. Anyone can call it, so it shares /health's reused answer
            app.MapGet("/pingsql", async (DatabaseHealth health) =>
                await health.IsHealthyAsync()
                    ? Results.Ok(new { success = "Connection successful" })
                    : Results.BadRequest(new { error = "Connection to SQL failed" }))
                .WithTags("Health")
                .WithSummary("Check the API can reach the database")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(400);

            // For uptime monitors and the container health check: says no more than up or down
            app.MapGet("/health", async (HttpContext http, DatabaseHealth health) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return await health.IsHealthyAsync()
                    ? Results.Ok(new { success = "Healthy" })
                    : Results.Json(new { error = "Unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            })
                .WithTags("Health")
                .WithSummary("200 when the API can query its database, 503 otherwise (checked at most every few seconds)")
                .Produces<SuccessResponse>()
                .Produces<ErrorResponse>(503);
        }
    }
}
