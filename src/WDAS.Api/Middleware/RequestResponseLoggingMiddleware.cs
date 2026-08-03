using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WDAS.Api.Middleware;

/// <summary>
/// Logs every https request/response (method, path, status, duration, body) via Serilog.
/// Bodies are size-capped and sensitive keys are redacted. Logging failures never break the API.
/// </summary>
public sealed class RequestResponseLoggingMiddleware
{
    private const int MaxBodyLength = 32 * 1024;
    private static readonly Regex SensitiveKeyRegex = new(
        "password|secret|token|authorization",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context);
        }
        finally
        {
            sw.Stop();
            try
            {
                await LogResponseAsync(context, buffer, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write request/response log entry.");
            }

            buffer.Position = 0;
            context.Response.Body = originalBody;
            await buffer.CopyToAsync(originalBody);
        }
    }

    private async Task LogResponseAsync(HttpContext context, MemoryStream buffer, long elapsedMs)
    {
        var request = context.Request;
        var path = request.Path.Value ?? string.Empty;
        var query = request.QueryString.HasValue ? request.QueryString.Value : string.Empty;
        var statusCode = context.Response.StatusCode;
        var bodyText = await ReadBodyAsync(buffer, context.Response.ContentType);

        if (string.IsNullOrEmpty(bodyText))
        {
            _logger.LogInformation(
                "https {Method} {Path}{Query} → {StatusCode} in {ElapsedMs}ms",
                request.Method,
                path,
                query,
                statusCode,
                elapsedMs);
        }
        else
        {
            _logger.LogInformation(
                "https {Method} {Path}{Query} → {StatusCode} in {ElapsedMs}ms Body: {ResponseBody}",
                request.Method,
                path,
                query,
                statusCode,
                elapsedMs,
                bodyText);
        }
    }

    private static async Task<string?> ReadBodyAsync(MemoryStream buffer, string? contentType)
    {
        if (buffer.Length == 0 || !IsLoggableContentType(contentType))
        {
            return null;
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var raw = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (raw.Length > MaxBodyLength)
        {
            raw = raw[..MaxBodyLength] + "…[truncated]";
        }

        return RedactSensitiveJson(raw);
    }

    private static bool IsLoggableContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return true;
        }

        var media = contentType.Split(';', 2)[0].Trim();
        return media.Contains("json", StringComparison.OrdinalIgnoreCase)
               || media.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
               || media.Equals("application/problem+json", StringComparison.OrdinalIgnoreCase)
               || media.Equals("application/xml", StringComparison.OrdinalIgnoreCase);
    }

    private static string RedactSensitiveJson(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            if (node is null)
            {
                return body;
            }

            RedactNode(node);
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        catch (JsonException)
        {
            return body;
        }
    }

    private static void RedactNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var property in obj.ToList())
                {
                    if (SensitiveKeyRegex.IsMatch(property.Key))
                    {
                        obj[property.Key] = "***REDACTED***";
                    }
                    else if (property.Value is not null)
                    {
                        RedactNode(property.Value);
                    }
                }
                break;
            case JsonArray arr:
                foreach (var item in arr)
                {
                    if (item is not null)
                    {
                        RedactNode(item);
                    }
                }
                break;
        }
    }

    private static bool ShouldSkip(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Skip binary attachment downloads (GET with file stream); still log JSON attachment metadata APIs.
        if (HttpMethods.IsGet(context.Request.Method)
            && path.StartsWith("/api/attachments/", StringComparison.OrdinalIgnoreCase)
            && LooksLikeFileDownload(path))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikeFileDownload(string path)
    {
        // e.g. /api/attachments/{id}/download or /api/attachments/{id}/content
        return path.Contains("/download", StringComparison.OrdinalIgnoreCase)
               || path.Contains("/content", StringComparison.OrdinalIgnoreCase)
               || path.Contains("/file", StringComparison.OrdinalIgnoreCase);
    }
}
