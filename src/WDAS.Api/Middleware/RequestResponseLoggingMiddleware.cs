using System.Diagnostics;

namespace WDAS.Api.Middleware;

/// <summary>
/// Lightweight request timing log. Does not buffer response bodies (body capture made
/// concurrent tab loads hang near the frontend 20s abort timeout).
/// </summary>
public sealed class RequestResponseLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RequestResponseLoggingMiddleware> _logger;

    public RequestResponseLoggingMiddleware(
        RequestDelegate next,
        ILogger<RequestResponseLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (ShouldSkip(context))
        {
            await _next(context);
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await _next(context);
        }
        finally
        {
            sw.Stop();
            var request = context.Request;
            var path = request.Path.Value ?? string.Empty;
            var query = request.QueryString.HasValue ? request.QueryString.Value : string.Empty;
            _logger.LogInformation(
                "HTTP {Method} {Path}{Query} → {StatusCode} in {ElapsedMs}ms",
                request.Method,
                path,
                query,
                context.Response.StatusCode,
                sw.ElapsedMilliseconds);
        }
    }

    private static bool ShouldSkip(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        return path.Equals("/health", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase);
    }
}
