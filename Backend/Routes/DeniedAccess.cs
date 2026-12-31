using Backend.Services;

namespace Backend.Routes
{
    // Behind a service of its own so tests can make it fail
    public class OtherAccountCheck(DatabaseServices db)
    {
        public virtual Task<bool> BelongsToAnotherAsync(OwnedKind kind, IReadOnlyCollection<Guid> ids, string userId) =>
            db.AnyBelongsToAnotherAsync(kind, ids, userId);
    }

    // Writes an access_denied security event when a request is refused and it names another account's
    // item. Someone else's and nonexistent IDs get the same answer and the same lookup; the answer is
    // never changed. Add to every signed-in route that takes an ID.
    public static class DeniedAccess
    {
        public static RouteHandlerBuilder LogsOtherAccountIds(this RouteHandlerBuilder route, OwnedKind kind,
            Func<EndpointFilterInvocationContext, IEnumerable<string?>?> ids) =>
            route.AddEndpointFilter(async (context, next) =>
            {
                var result = await next(context);
                // The refusals an ID can cause: 404, or 400 "Parent folder not found"
                if (result is IStatusCodeHttpResult { StatusCode: 400 or 404 })
                    await CheckAsync(context, kind, ids);
                return result;
            });

        public static Func<EndpointFilterInvocationContext, IEnumerable<string?>> RouteId(string name) =>
            context => [context.HttpContext.Request.RouteValues[name] as string];

        // The request body bound to the route's handler
        public static T? Body<T>(this EndpointFilterInvocationContext context) where T : class =>
            context.Arguments.OfType<T>().FirstOrDefault();

        private static async Task CheckAsync(EndpointFilterInvocationContext context, OwnedKind kind,
            Func<EndpointFilterInvocationContext, IEnumerable<string?>?> ids)
        {
            var http = context.HttpContext;
            try
            {
                var named = ids(context)?.ToList() ?? [];
                // Longer requests are refused for their length (one over, for a destination folder)
                if (named.Count > RequestLimits.MaxIds(http.RequestServices.GetRequiredService<IConfiguration>()) + 1)
                    return;

                var guids = new HashSet<Guid>();
                foreach (var id in named)
                    if (Guid.TryParse(id, out var guid))
                        guids.Add(guid);

                if (guids.Count > 0 && await http.RequestServices.GetRequiredService<OtherAccountCheck>()
                        .BelongsToAnotherAsync(kind, guids, http.User.GetUserId()))
                    SecurityEventLog.TryLog(SecurityEvent.AccessDenied, http);
            }
            catch (Exception ex)
            {
                // Only the type: an exception's text could quote the request
                http.RequestServices.GetService<ILogger<OtherAccountCheck>>()?.LogWarning(
                    "Could not check a refused request for another account's items ({Error})", ex.GetType().Name);
            }
        }
    }
}
