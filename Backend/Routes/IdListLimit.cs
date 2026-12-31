using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Routes
{
    // The body limit of the routes that take a list of IDs (see RequestLimits.MaxIdListBytes). The
    // server answers 413 to a larger one.
    public static class IdListLimit
    {
        public static RequestSizeLimitAttribute For(IEndpointRouteBuilder app) =>
            new(RequestLimits.MaxIdListBytes(app.ServiceProvider.GetRequiredService<IConfiguration>()));
    }
}
