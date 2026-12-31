using Backend.Models;
using Backend.Services;

namespace Backend.Routes
{
    public static class ZipResults
    {
        // The zip is written straight to the response as it is made. The status has already gone out
        // by then, so a failure aborts the connection: the client sees a failed download, never a
        // zip that looks complete.
        public static IResult Zip(HttpContext http, FileServices fs, ZipPlan plan, ILogger logger) =>
            Results.Stream(async body =>
            {
                try
                {
                    await fs.WriteZipAsync(plan, body, http.RequestAborted);
                }
                catch (Exception ex)
                {
                    if (!http.RequestAborted.IsCancellationRequested)
                        logger.LogError(ex, "Sending a zip failed");
                    http.Abort();
                }
            }, "application/zip", plan.FileName);
    }
}
