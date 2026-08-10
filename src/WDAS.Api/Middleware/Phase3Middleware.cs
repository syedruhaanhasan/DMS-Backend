using WDAS.Application.Abstractions;
using WDAS.Application.Models;
using WDAS.Domain.Enums;

namespace WDAS.Api.Middleware;

public class AuditViewMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IServiceScopeFactory _scopeFactory;

    public AuditViewMiddleware(RequestDelegate next, IServiceScopeFactory scopeFactory)
    {
        _next = next;
        _scopeFactory = scopeFactory;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context);

        if (context.User.Identity?.IsAuthenticated != true ||
            !HttpMethods.IsGet(context.Request.Method) ||
            context.Response.StatusCode >= 400)
        {
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        if (!TryResolveDocumentView(path, out var documentId))
        {
            // Skip collection/list GETs — auditing every inbox/history poll caused severe lag.
            return;
        }

        int actorIdCopy;
        try
        {
            var currentUser = context.RequestServices.GetRequiredService<ICurrentUserService>();
            actorIdCopy = currentUser.UserId;
        }
        catch
        {
            return;
        }

        var pathCopy = path;
        var docIdCopy = documentId;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                await auditWriter.WriteAsync(
                    new AuditWriteRequest(
                        AuditEventType.View,
                        $"GET {pathCopy}",
                        docIdCopy,
                        EntityType: "HttpRequest",
                        EntityId: pathCopy,
                        ActorUserId: actorIdCopy),
                    CancellationToken.None);
            }
            catch
            {
                // Never fail user browsing because of audit side-effects.
            }
        });
    }

    /// <summary>
    /// Only single-document / attachment views are audited (not list/search endpoints).
    /// </summary>
    private static bool TryResolveDocumentView(string path, out int? documentId)
    {
        documentId = null;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !segments[0].Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // /api/documents/{id} or /api/documents/{id}/...
        if (segments[1].Equals("documents", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(segments[2], out var docId))
        {
            documentId = docId;
            return true;
        }

        // /api/repository/{archiveId} (not /api/repository/documents)
        if (segments[1].Equals("repository", StringComparison.OrdinalIgnoreCase)
            && segments.Length >= 3
            && !segments[2].Equals("documents", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // /api/attachments/{id}/...
        if (segments[1].Equals("attachments", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(segments[2], out _))
        {
            return true;
        }

        return false;
    }
}

public class StepUpAuthMiddleware
{
    private readonly RequestDelegate _next;

    public StepUpAuthMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Method is "POST" &&
            context.Request.Path.Value?.Contains("/workflow-steps/", StringComparison.OrdinalIgnoreCase) == true &&
            (context.Request.Path.Value.Contains("/approve", StringComparison.OrdinalIgnoreCase) ||
             context.Request.Path.Value.Contains("/reject", StringComparison.OrdinalIgnoreCase)))
        {
            var requiresStepUp = context.Request.Headers.ContainsKey("X-Requires-Step-Up");
            var verified = context.Request.Headers["X-Step-Up-Verified"].FirstOrDefault() == "true";

            if (requiresStepUp && !verified)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new StepUpChallengeDto(true, "Step-up authentication required for this action."));
                return;
            }
        }

        await _next(context);
    }
}
