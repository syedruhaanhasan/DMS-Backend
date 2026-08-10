using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using WDAS.Api.Middleware;
using WDAS.Api.Swagger;
using WDAS.Infrastructure;
using WDAS.Infrastructure.Seeding;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // ── Logging ────────────────────────────────────────────────────────────────
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            path: "logs/wdas-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            shared: true));

    // ── Listen URL (outside IIS only) ──────────────────────────────────────────
    // IIS owns the listen port via site bindings — never force one in-process.
    if (!IsRunningUnderIis()
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS"))
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORTS")))
    {
        builder.WebHost.UseUrls("http://0.0.0.0:5110");
    }

    // ── Controllers ────────────────────────────────────────────────────────────
    builder.Services.AddControllers()
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            // Persist/return UTC with Z so clients don't treat timestamps as local.
            options.JsonSerializerOptions.Converters.Add(new WDAS.Api.Serialization.UtcDateTimeJsonConverter());
            options.JsonSerializerOptions.Converters.Add(new WDAS.Api.Serialization.UtcNullableDateTimeJsonConverter());
        });

    // ── Swagger ────────────────────────────────────────────────────────────────
    builder.Services.AddWdasSwagger();

    // ── CORS ───────────────────────────────────────────────────────────────────
    // "AllowAll" is the active policy (used in the pipeline below).
    // The named-origins policy is available if you need stricter control later.
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowAll", policy =>
            policy.AllowAnyOrigin()
                  .AllowAnyHeader()
                  .AllowAnyMethod());

        var allowedHosts = builder.Configuration
            .GetSection("Cors:AllowedHosts")
            .Get<string[]>()
            ?? ["localhost", "127.0.0.1", "192.168.100.26", "192.168.100.31"];

        options.AddPolicy("AllowNamedOrigins", policy =>
            policy.SetIsOriginAllowed(origin =>
                {
                    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
                    return allowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);
                })
                .AllowAnyHeader()
                .AllowAnyMethod());
    });

    // ── Infrastructure / Health ────────────────────────────────────────────────
    builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
    builder.Services.AddHealthChecks();

    // ══════════════════════════════════════════════════════════════════════════
    //  MIDDLEWARE PIPELINE — order matters
    // ══════════════════════════════════════════════════════════════════════════
    var app = builder.Build();

    // 1. CORS — must be first so the browser's OPTIONS preflight always gets
    //    an Access-Control-Allow-Origin header, even when later middleware
    //    short-circuits the request (e.g. auth failures, exceptions).
    app.UseCors("AllowAll");

    // 2. Request/response logging — buffers bodies for structured logs.
    app.UseMiddleware<RequestResponseLoggingMiddleware>();

    // 3. Global exception handler — converts unhandled exceptions to JSON errors.
    //    Runs after CORS so error responses also carry CORS headers.
    app.UseMiddleware<ExceptionHandlingMiddleware>();

    // 4. Serilog HTTP request logging.
    app.UseSerilogRequestLogging();

    // 5. Swagger UI (dev or when explicitly enabled).
    if (app.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("Swagger:Enabled"))
    {
        app.UseWdasSwaggerUi();
    }

    // 6. Authentication & authorisation.
    app.UseAuthentication();
    app.UseAuthorization();

    // 7. Custom auth/audit middlewares (must run after UseAuthorization so the
    //    ClaimsPrincipal is fully populated).
    app.UseMiddleware<StepUpAuthMiddleware>();
    app.UseMiddleware<AuditViewMiddleware>();

    // 8. Endpoints.
    app.MapControllers();
    app.MapHealthChecks("/health");

    // ── Database bootstrap ─────────────────────────────────────────────────────
    if (!app.Environment.IsEnvironment("Testing"))
    {
        var dbProvider = WDAS.Infrastructure.Persistence.DatabaseConnection
            .ResolveProvider(builder.Configuration);

        app.Logger.LogInformation("Database provider: {Provider}", dbProvider);

        if (dbProvider == WDAS.Infrastructure.Persistence.DatabaseProviderKind.SqlServer)
        {
            WDAS.Infrastructure.Persistence.SqlServerSchemaBootstrap
                .ValidateConfiguration(builder.Configuration);
        }

        await DatabaseSeeder.SeedAsync(app.Services);
    }

    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly.");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

// ── Helpers ────────────────────────────────────────────────────────────────────
static bool IsRunningUnderIis() =>
    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_POOL_ID"))
    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_PORT"))
    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_IIS_PHYSICAL_PATH"));

public partial class Program;