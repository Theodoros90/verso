using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Ingestion;

namespace Verso.Application.Forms;

/// <summary>A customer form as the page shows it (ADR 0071): the form, when the link stops working, and a proof-of-work challenge.</summary>
public sealed record PublicFormDto(string Name, IReadOnlyList<FormRunFieldDto> Fields, DateTimeOffset ExpiresAt, string Challenge, int Bits);

/// <summary>The customer's answers, the solved challenge, and the hidden field a person leaves empty.</summary>
public sealed record PublicFormAnswersRequest(JsonElement Answers, string? Challenge, string? Nonce, string? Website);

/// <summary>Sent: the page says thank you. Nothing else is told to the sender.</summary>
public sealed record PublicFormReceivedDto(bool Received);

/// <summary>The identity recorded on runs a customer's answers start (ADR 0071).</summary>
public sealed class PublicFormUser : ICurrentUser
{
    public const string ActorId = "verso.public-form";
    public const string ActorName = "Customer form";

    public string Id => ActorId;
    public string Name => ActorName;
    public IReadOnlyCollection<string> Roles => [];
}

/// <summary>
/// Customer forms through personal one-use links (ADR 0071). No sign-in: the link's token is the only credential. Every way a link can't be used
/// (unknown, used, expired, its workflow no longer has a customer form) answers the same 404, so links can't be probed.
/// </summary>
public sealed partial class PublicFormService(
    IVersoDbContext db, IExecutionJobs jobs, IFormLinkKeys keys, IOptions<PublicFormOptions> options, TimeProvider clock, ILoggerFactory loggers)
{
    public const string EntityType = "FormRequest";

    public static class Actions
    {
        /// <summary><c>{ requestId, workflowKey, fields }</c>: never a value, never the client's address.</summary>
        public const string PublicFormSubmitted = "PublicFormSubmitted";

        /// <summary><c>{ requestId, reason }</c>: honeypot.</summary>
        public const string PublicFormRefused = "PublicFormRefused";
    }

    public static AppError LinkInvalid() => AppError.NotFound("form.link_invalid", "This link is no longer valid. Ask the bank for a new one.");

    public bool Enabled => options.Value.Enabled && keys.IsConfigured;

    public async Task<Result<PublicFormDto>> GetAsync(string token, CancellationToken ct)
    {
        var found = await FindAsync(token, ct);
        if (found.Error is not null)
        {
            return found.Error;
        }

        return new PublicFormDto(found.Form!.Name, found.Form.Fields, found.Request!.ExpiresAt, Challenge(found.Request.TokenHash), options.Value.ProofOfWorkBits);
    }

    public async Task<Result<PublicFormReceivedDto>> SubmitAsync(string token, PublicFormAnswersRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var found = await FindAsync(token, ct);
        if (found.Error is not null)
        {
            return found.Error;
        }

        var link = found.Request!;
        var now = clock.GetUtcNow();
        if (!string.IsNullOrEmpty(request.Website))
        {
            // A person never sees the field; something filled it in. Answered as received, nothing done, the link stays usable.
            db.AuditEntries.Add(AuditEntry.Record(Actions.PublicFormRefused, EntityType, link.Id.ToString(), PublicFormUser.ActorId, PublicFormUser.ActorName, now,
                JsonSerializer.Serialize(new { requestId = link.Id, reason = "honeypot" }), Activity.Current?.TraceId.ToHexString()));
            await db.SaveChangesAsync(ct);
            return new PublicFormReceivedDto(true);
        }

        if (!ChallengeHolds(request.Challenge, request.Nonce, link.TokenHash, now))
        {
            return new AppError(ErrorKind.Validation, "form.challenge_failed", "The page's check didn't pass. Reload the page and send the form again.",
                new Dictionary<string, string[]> { ["challenge"] = ["Reload the page and send the form again."] });
        }

        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var usedToday = await db.FormRequests.CountAsync(r => r.WorkflowId == link.WorkflowId && r.UsedAt != null && r.UsedAt >= dayStart, ct);
        if (usedToday >= options.Value.DailyCapPerWorkflow)
        {
            return new AppError(ErrorKind.TooManyRequests, "form.daily_cap", "The bank can't take more answers to this form today. Try again tomorrow.");
        }

        if (request.Answers.ValueKind != JsonValueKind.Object)
        {
            return Validation("answers", "Send the answers as an object.");
        }

        var fields = FormSubmissionStep.Fields(found.Trigger!.Config);
        var issues = FormSubmissionStep.Check(request.Answers, fields);
        if (issues.Count > 0)
        {
            return new AppError(ErrorKind.Validation, "form.answers_invalid", "Some answers need attention.",
                issues.GroupBy(i => string.IsNullOrEmpty(i.Field) ? "answers" : "answers." + i.Field).ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray()));
        }

        // The run data: the answers, plus what the link carries under formRequest (no field may use that name).
        var data = (JsonObject)JsonNode.Parse(request.Answers.GetRawText())!;
        var carried = JsonNode.Parse(link.Carried) as JsonObject ?? new JsonObject();
        carried["id"] = link.Id.ToString();
        data[FormSubmissionStep.RequestField] = carried;

        var tracked = await db.FormRequests.SingleAsync(r => r.Id == link.Id, ct);
        db.AuditEntries.Add(AuditEntry.Record(Actions.PublicFormSubmitted, EntityType, link.Id.ToString(), PublicFormUser.ActorId, PublicFormUser.ActorName, now,
            JsonSerializer.Serialize(new { requestId = link.Id, workflowKey = link.WorkflowKey, fields = fields.Count }), Activity.Current?.TraceId.ToHexString()));

        // The run and the used link are saved together: the run's own save (SubmitAsync) commits the tracked link change too. A second answer at the same
        // moment fails on the link's row version or the run key, and is told the link is no longer valid.
        var executions = new ExecutionService(db, jobs, new PublicFormUser(), clock, loggers.CreateLogger<ExecutionService>());
        Result<Submission> submitted;
        try
        {
            tracked.Use(now); // the run id is filled in below, once known
            using var payload = JsonDocument.Parse(data.ToJsonString());
            submitted = await executions.SubmitAsync(link.WorkflowKey, FormLinks.RunKeyPrefix + link.Id.ToString("N"), link.Id.ToString("N"),
                new SubmitExecutionRequest(payload.RootElement, found.Trigger.Id), ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return LinkInvalid();
        }

        if (!submitted.IsSuccess || !submitted.Value!.Created)
        {
            db.ChangeTracker.Clear();
            return submitted.IsSuccess ? LinkInvalid() : submitted.Error!;
        }

        await db.FormRequests.Where(r => r.Id == link.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExecutionId, submitted.Value.Execution.ExecutionId), CancellationToken.None);
        return new PublicFormReceivedDto(true);
    }

    private sealed record Found(FormRequest? Request, WorkflowNode? Trigger, FormRunDto? Form, AppError? Error);

    private async Task<Found> FindAsync(string token, CancellationToken ct)
    {
        if (!FormLinks.IsToken(token))
        {
            return new(null, null, null, LinkInvalid());
        }

        var hash = FormLinks.Hash(token);
        var link = await db.FormRequests.AsNoTracking().SingleOrDefaultAsync(r => r.TokenHash == hash, ct);
        if (link is null || !link.IsUsable(clock.GetUtcNow())
            || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(link.TokenHash), Convert.FromHexString(hash)))
        {
            return new(null, null, null, LinkInvalid());
        }

        var workflow = await db.Workflows.AsNoTracking().Include(w => w.Versions).SingleOrDefaultAsync(w => w.Id == link.WorkflowId, ct);
        if (workflow is null || !workflow.IsActive || workflow.LatestPublished is not { } version
            || FormRunStep.Read(version.Definition, FormSubmissionStep.AccessPortal) is not { } form)
        {
            return new(null, null, null, LinkInvalid());
        }

        var trigger = WorkflowDefinitionParser.Parse(version.Definition).Definition!.Nodes.First(n => n.Id == form.Start);
        return new(link, trigger, form, null);
    }

    /// <summary><c>{issued unix seconds}.{16 random hex}.{tag}</c>: the tag binds the time and random part to this link.</summary>
    private string Challenge(string tokenHash)
    {
        var body = $"{clock.GetUtcNow().ToUnixTimeSeconds()}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}";
        return $"{body}.{keys.Tag(body + "." + tokenHash)}";
    }

    private bool ChallengeHolds(string? challenge, string? nonce, string tokenHash, DateTimeOffset now)
    {
        if (challenge is null || nonce is null || challenge.Length > 120)
        {
            return false;
        }

        var parts = challenge.Split('.');
        if (parts.Length != 3 || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var issued))
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(issued);
        if (age < TimeSpan.FromMinutes(-1) || age > options.Value.ChallengeLifetime)
        {
            return false;
        }

        var expected = keys.Tag($"{parts[0]}.{parts[1]}.{tokenHash}");
        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(expected), System.Text.Encoding.ASCII.GetBytes(parts[2]))
            && FormLinks.Solves(challenge, nonce, options.Value.ProofOfWorkBits);
    }

    private static AppError Validation(string field, string message) =>
        new(ErrorKind.Validation, "validation", message, new Dictionary<string, string[]> { [field] = [message] });
}
