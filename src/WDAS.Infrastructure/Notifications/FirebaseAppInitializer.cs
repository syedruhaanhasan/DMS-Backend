using System.Text.Json;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WDAS.Application.Options;

namespace WDAS.Infrastructure.Notifications;

/// <summary>
/// Initializes the default <see cref="FirebaseApp"/> once at startup when FCM credentials are configured.
/// </summary>
public sealed class FirebaseAppInitializer : IHostedService
{
    private readonly PushOptions _options;
    private readonly IHostEnvironment _env;
    private readonly ILogger<FirebaseAppInitializer> _logger;

    public FirebaseAppInitializer(
        IOptions<PushOptions> options,
        IHostEnvironment env,
        ILogger<FirebaseAppInitializer> logger)
    {
        _options = options.Value;
        _env = env;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (FirebaseApp.DefaultInstance is not null)
        {
            return Task.CompletedTask;
        }

        try
        {
            var resolved = ResolveCredential();
            if (resolved is null)
            {
                _logger.LogInformation(
                    "FCM not configured — place secrets/firebase-service-account.json (see docs/FCM.md).");
                return Task.CompletedTask;
            }

            var appOptions = new AppOptions { Credential = resolved.Credential };
            var projectId = !string.IsNullOrWhiteSpace(_options.FcmProjectId)
                ? _options.FcmProjectId
                : resolved.ProjectId;
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                appOptions.ProjectId = projectId;
            }

            FirebaseApp.Create(appOptions);
            _logger.LogInformation(
                "Firebase Admin initialized for FCM (project {ProjectId}).",
                appOptions.ProjectId ?? "(from credentials)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize Firebase Admin — FCM pushes will be skipped.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private sealed record ResolvedCredential(GoogleCredential Credential, string? ProjectId);

    private ResolvedCredential? ResolveCredential()
    {
        if (!string.IsNullOrWhiteSpace(_options.FcmCredentialsJson))
        {
            var json = _options.FcmCredentialsJson;
            return new ResolvedCredential(GoogleCredential.FromJson(json), TryReadProjectId(json));
        }

        if (string.IsNullOrWhiteSpace(_options.FcmCredentialsPath))
        {
            return null;
        }

        var path = _options.FcmCredentialsPath;
        if (!Path.IsPathRooted(path))
        {
            path = Path.Combine(_env.ContentRootPath, path);
        }

        if (!File.Exists(path))
        {
            _logger.LogWarning("FCM credentials file not found: {Path}", path);
            return null;
        }

        var fileJson = File.ReadAllText(path);
        return new ResolvedCredential(GoogleCredential.FromJson(fileJson), TryReadProjectId(fileJson));
    }

    private static string? TryReadProjectId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("project_id", out var prop))
            {
                return prop.GetString();
            }
        }
        catch
        {
            // ignore — FirebaseAdmin validates the credential itself
        }

        return null;
    }
}
