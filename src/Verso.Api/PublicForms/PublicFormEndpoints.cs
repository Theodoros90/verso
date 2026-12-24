using System.Threading.RateLimiting;
using Verso.Api.Common;
using Verso.Application;
using Verso.Application.Forms;

namespace Verso.Api.PublicForms;

/// <summary>
/// Customer forms through personal one-use links (ADR 0071): the only endpoints without sign-in. The bank's reverse proxy publishes these paths, the page
/// <c>/f/*</c> and the SPA's assets, nothing else. Off (404) until <c>PublicForms:Enabled</c> is true. Contract documented in docs/api.md#customer-forms.
/// </summary>
public static class PublicFormEndpoints
{
    /// <summary>Rate-limit policy per client address (<c>PublicForms:PerAddressPerMinute</c>).</summary>
    public const string RateLimit = "public-forms";

    public static IEndpointRouteBuilder MapPublicFormEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/public/forms")
            .WithTags("Customer forms")
            .AllowAnonymous()
            .RequireRateLimiting(RateLimit)
            .DisableAntiforgery() // no cookies: the token in the path is the only credential
            .AddEndpointFilter(async (context, next) =>
            {
                var headers = context.HttpContext.Response.Headers;
                headers.CacheControl = "no-store";
                headers["Referrer-Policy"] = "no-referrer";
                headers["X-Content-Type-Options"] = "nosniff";
                return context.HttpContext.RequestServices.GetRequiredService<PublicFormService>().Enabled
                    ? await next(context)
                    : PublicFormService.LinkInvalid().ToProblem();
            });

        group.MapGet("/{token}", async (string token, PublicFormService service, CancellationToken ct) => (await service.GetAsync(token, ct)).ToResult())
            .WithName("GetPublicForm")
            .Produces<PublicFormDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/{token}", async (string token, PublicFormAnswersRequest request, PublicFormService service, CancellationToken ct) =>
            {
                var result = await service.SubmitAsync(token, request, ct);
                return result.IsSuccess ? Results.Accepted(value: result.Value) : result.Error!.ToProblem();
            })
            .WithName("SubmitPublicForm")
            .Produces<PublicFormReceivedDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        return app;
    }

    /// <summary>A fixed window per client address. Behind the reverse proxy the address comes from X-Forwarded-For (ForwardedHeaders:KnownProxies).</summary>
    public static RateLimitPartition<string> Partition(HttpContext http, int perMinute) => RateLimitPartition.GetFixedWindowLimiter(
        "public:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
}
