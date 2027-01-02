using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.Server.IIS;
using Verso.Api.Assistant;
using Verso.Archives;
using Verso.Api.Audit;
using Verso.Api.Auth;
using Verso.Api.Common;
using Verso.Api.Documents;
using Verso.Api.Executions;
using Verso.Api.Health;
using Verso.Api.Ingestion;
using Verso.Api.Connections;
using Verso.Api.Mail;
using Verso.Api.Realtime;
using Verso.Api.Templates;
using Verso.Api.Uploads;
using Verso.Api.PublicForms;
using Verso.Api.Configuration;
using Verso.Api.Webhooks;
using Verso.Api.Workflows;
using Verso.Application;
using Verso.Application.Assistant;
using Verso.Application.Executions;
using Verso.Infrastructure;
using Verso.Infrastructure.Documents;
using Verso.Infrastructure.Jobs;

var builder = WebApplication.CreateBuilder(args);

// Sign-in (plan §7): Entra ID access tokens, or synthetic users in Development/Testing only. Refuses to start when
// the configuration is unsafe (Development sign-in elsewhere, or Entra without tenant/client id).
builder.AddVersoAuth();

// Limits (plan §7). Request bodies are capped for every endpoint (the largest legitimate one is a template draft), except the
// file upload route, which raises the limit of its own requests to Limits:MaxUploadBytes + 1 MB (ADR 0023). Submissions and
// uploads are additionally rate-limited per user.
var limits = builder.Configuration.GetSection("Limits");
var maxBodyBytes = limits.GetValue("MaxRequestBodyBytes", 2L * 1024 * 1024);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxBodyBytes);
builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = maxBodyBytes);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(ExecutionEndpoints.SubmissionRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst(AuthSetup.IdClaim)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limits.GetValue("SubmissionsPerMinute", 120),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
    options.AddPolicy(UploadEndpoints.UploadRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst(AuthSetup.IdClaim)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limits.GetValue("UploadsPerMinute", 30),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
    // Customer forms (ADR 0071): no sign-in, so per client address.
    var publicFormsPerMinute = Verso.Infrastructure.DependencyInjection.PublicFormOptionsFrom(builder.Configuration).PerAddressPerMinute;
    options.AddPolicy(Verso.Api.PublicForms.PublicFormEndpoints.RateLimit, http => Verso.Api.PublicForms.PublicFormEndpoints.Partition(http, publicFormsPerMinute));
    options.OnRejected = (ctx, _) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "60";
        return ValueTask.CompletedTask;
    };
});

// Log provider and JSON format come from the "Logging" section of appsettings.json.
builder.Services.AddHttpLogging(options =>
{
    // Method, path, status and duration only. Never headers or bodies: they may carry tokens or payload data.
    options.LoggingFields = HttpLoggingFields.RequestMethod
                            | HttpLoggingFields.RequestPath
                            | HttpLoggingFields.ResponseStatusCode
                            | HttpLoggingFields.Duration;
    options.CombineLogs = true;
});

builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = ctx =>
{
    // Problems produced by the framework (sign-in, authorization, limits) get a stable code like ours.
    if (!ctx.ProblemDetails.Extensions.ContainsKey("code"))
    {
        var code = ctx.ProblemDetails.Status switch
        {
            StatusCodes.Status401Unauthorized => "unauthenticated",
            StatusCodes.Status403Forbidden => "forbidden",
            StatusCodes.Status413PayloadTooLarge => "request_too_large",
            StatusCodes.Status429TooManyRequests => "rate_limited",
            _ => null,
        };
        if (code is not null)
        {
            ctx.ProblemDetails.Extensions["code"] = code;
        }
    }
});

// The SPA is served from its own origin in production (docs/runbook.md); allow only the origins configured.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (corsOrigins.Length > 0)
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()
        .WithExposedHeaders("ETag", "Location", CorrelationId.Header, ExecutionEndpoints.ExecutionIdHeader, ExecutionEndpoints.ResultHeader, ExecutionEndpoints.PreferenceApplied)));
}

builder.Services.AddOpenApi();
// The Assistant's model server (ADR 0045): an API connection key and a model name, set by administrators; without both the page says it is not set up.
builder.Services.AddSingleton(builder.Configuration.GetSection(AssistantOptions.Section).Get<AssistantOptions>() ?? new AssistantOptions());
builder.Services.AddVersoApplication();
// Answering a submission with its document (ADR 0086): only the API waits, so only the API has these.
builder.Services.AddSingleton(limits.Get<ReturnDocumentOptions>() ?? new ReturnDocumentOptions());
builder.Services.AddSingleton<WaitingPlaces>();
builder.Services.AddScoped<ReturnedDocumentService>();
builder.Services.AddVersoArchives(); // the 7z and RAR reader File upload unpacks with (Verso.Archives, ADR 0072 addendum 1)
builder.Services.AddVersoPersistence(builder.Configuration);
builder.Services.AddHealthChecks().AddVersoDatabaseCheck();

// Background jobs: the API only enqueues (Hangfire client); the Worker runs them. Never Chromium here.
builder.Services.AddVersoJobClient(builder.Configuration);

// Real-time notifications (plan §5.5). The relay reads finished work from the database and pushes it to SignalR.
builder.Services.AddSignalR();
builder.Services.AddSingleton<IPreviewNotifier, SignalRPreviewNotifier>();
builder.Services.AddHostedService<PreviewReadyRelay>();
builder.Services.AddSingleton<IExecutionNotifier, SignalRExecutionNotifier>();
builder.Services.AddHostedService<ExecutionEventRelay>();

// Archived documents are read for downloads (the Worker writes them); both use Documents:RootPath.
builder.Services.AddVersoDocumentStore(builder.Configuration);

// Behind the bank's reverse proxy (ADR 0071): the client address comes from X-Forwarded-For, but only from the proxies listed.
var knownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
if (knownProxies.Length > 0)
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor;
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear();
        foreach (var proxy in knownProxies)
        {
            o.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
        }
    });
}

var app = builder.Build();

if (knownProxies.Length > 0)
{
    app.UseForwardedHeaders();
}


app.UseCorrelationId();
app.UseHttpLogging();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (corsOrigins.Length > 0)
{
    app.UseCors();
}

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// The contract document: Development and Testing only (the contract test reads it).
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
{
    app.MapOpenApi().AllowAnonymous();
}

app.MapHealthEndpoints();
app.MapAuthEndpoints();
app.MapTemplateEndpoints();
app.MapDocumentCategoryEndpoints();
app.MapFormatSettingsEndpoints();
app.MapSharedImageEndpoints();
app.MapScriptLibraryEndpoints();
app.MapDatabaseCommandEndpoints();
app.MapExcelTemplateEndpoints();
app.MapEmailRelayEndpoints();
app.MapDatabaseConnectionEndpoints();
app.MapMailboxConnectionEndpoints();
app.MapSftpConnectionEndpoints();
app.MapFtpsConnectionEndpoints();
app.MapSharePointConnectionEndpoints();
app.MapAzureBlobConnectionEndpoints();
app.MapS3ConnectionEndpoints();
app.MapPrinterConnectionEndpoints();
app.MapSignatureConnectionEndpoints();
app.MapApiConnectionEndpoints();
app.MapSmsConnectionEndpoints();
app.MapPdfPreviewEndpoints();
app.MapTemplateTextEndpoints();
app.MapWorkflowEndpoints();
app.MapAiConnectionEndpoints();
app.MapMappingSuggestionEndpoints();
app.MapWebhookEndpoints();
app.MapAssistantEndpoints();
app.MapConfigurationEndpoints();
app.MapExecutionEndpoints();
app.MapUploadEndpoints();
app.MapPublicFormEndpoints();
app.MapDocumentEndpoints();
app.MapAuditEndpoints();
app.MapFolderInputEndpoints();
app.MapHub<ExecutionsHub>(ExecutionsHub.Path).RequireAuthorization(Policies.Read);

app.Run();

/// <summary>Entry point; public so integration tests can host the API with WebApplicationFactory.</summary>
public partial class Program;
