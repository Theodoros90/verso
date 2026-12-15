using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Domain.Audit;
using Verso.Domain.Templates;
using Verso.Rendering.Binding;

namespace Verso.Application.Configuration;

/// <summary>The workspace's format settings (docs/api.md#format-settings, ADR 0049). <see cref="UpdatedAt"/> is null while the defaults apply.</summary>
public sealed record FormatSettingsDto(
    string DatePattern, string TimePattern, string DateTimePattern, string DecimalSeparator, string ThousandsSeparator,
    string CurrencySymbol, string CurrencyPosition, bool CurrencySpaced, DateTimeOffset? UpdatedAt);

public sealed record UpdateFormatSettingsRequest(
    string? DatePattern, string? TimePattern, string? DateTimePattern, string? DecimalSeparator, string? ThousandsSeparator,
    string? CurrencySymbol, string? CurrencyPosition, bool? CurrencySpaced);

/// <summary>
/// How dates, times, numbers and money are written by default (ADR 0049). Administrators change it; template and workflow versions copy it when
/// published, so a change affects only versions published afterwards. Every change is audited with the old and new values.
/// </summary>
public sealed class FormatSettingsService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "FormatSettings";

    public static class Actions
    {
        public const string Changed = "FormatSettingsChanged";
    }

    /// <summary>The settings in force now: what publishing freezes, and what drafts, previews and test runs use.</summary>
    public static async Task<FormatOptions> CurrentAsync(IVersoDbContext db, CancellationToken ct)
    {
        var value = await db.FormatSettings.AsNoTracking().Where(s => s.Id == FormatSettings.SingletonId).Select(s => s.Value).SingleOrDefaultAsync(ct);
        return FormatOptions.OrDefault(value);
    }

    public async Task<FormatSettingsDto> GetAsync(CancellationToken ct)
    {
        var row = await db.FormatSettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == FormatSettings.SingletonId, ct);
        return ToDto(FormatOptions.OrDefault(row?.Value), row?.UpdatedAt);
    }

    public async Task<Result<FormatSettingsDto>> UpdateAsync(UpdateFormatSettingsRequest request, CancellationToken ct)
    {
        var options = new FormatOptions(
            request.DatePattern ?? "", request.TimePattern ?? "", request.DateTimePattern ?? "", request.DecimalSeparator ?? "",
            request.ThousandsSeparator ?? "", request.CurrencySymbol ?? "", request.CurrencyPosition ?? "", request.CurrencySpaced ?? false);
        if (FormatOptions.Validate(options) is { } errors)
        {
            return AppError.Validation(errors.ToDictionary(e => e.Key, e => e.Value));
        }

        var row = await db.FormatSettings.SingleOrDefaultAsync(s => s.Id == FormatSettings.SingletonId, ct);
        var before = FormatOptions.OrDefault(row?.Value);
        if (row is not null && before == options)
        {
            return ToDto(options, row.UpdatedAt); // nothing changed: no audit row
        }

        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = FormatSettings.Create(options.ToJson(), user.Id, now);
            db.FormatSettings.Add(row);
        }
        else
        {
            row.Update(options.ToJson(), user.Id, now);
        }

        db.AuditEntries.Add(AuditEntry.Record(
            Actions.Changed, EntityType, FormatSettings.SingletonId.ToString(System.Globalization.CultureInfo.InvariantCulture), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { from = before, to = options }, JsonSerializerOptions.Web), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);
        return ToDto(options, now);
    }

    private static FormatSettingsDto ToDto(FormatOptions o, DateTimeOffset? updatedAt) =>
        new(o.DatePattern, o.TimePattern, o.DateTimePattern, o.DecimalSeparator, o.ThousandsSeparator, o.CurrencySymbol, o.CurrencyPosition, o.CurrencySpaced, updatedAt);
}
