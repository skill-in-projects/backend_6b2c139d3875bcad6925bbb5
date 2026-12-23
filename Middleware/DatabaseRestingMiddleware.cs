using System.Text.Json;

namespace Backend.Middleware;

/// <summary>
/// When the project's database is over its monthly limit, PostgreSQL refuses with a message that says "exceeded" and "quota".
/// This answers 503 with code database_resting, which the frontend shows as a calm "resting" page.
/// </summary>
public class DatabaseRestingMiddleware
{
    private readonly RequestDelegate _next;

    public DatabaseRestingMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex) when (IsQuotaRefusal(ex) && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                code = "database_resting",
                error = "This app is resting and will be back soon."
            }));
        }
    }

    private static bool IsQuotaRefusal(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex.Message.Contains("exceeded", StringComparison.OrdinalIgnoreCase) &&
                ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
