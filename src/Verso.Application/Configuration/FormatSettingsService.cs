using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Domain.Audit;
using Verso.Domain.Templates;
using Verso.Rendering.Binding;

namespace Verso.Application.Configuration;

/// <summary>The default format set (docs/api.md#format-settings, ADR 0049). <see cref="UpdatedAt"/> is null while the built-in defaults apply.</summary>
public sealed record FormatSettingsDto(
    string DatePattern, string TimePattern, string DateTimePattern, string DecimalSeparator, string ThousandsSeparator,
    string CurrencySymbol, string CurrencyPosition, bool CurrencySpaced, DateTimeOffset? UpdatedAt);

public sealed record UpdateFormatSettingsRequest(
    string? DatePattern, string? TimePattern, string? DateTimePattern, string? DecimalSeparator, string? ThousandsSeparator,
    string? CurrencySymbol, string? CurrencyPosition, bool? CurrencySpaced);

/// <summary>Chooses the format set (ADR 0053) a template or workflow freezes on its next published version, or clears the choice (the default set) when <c>FormatKey</c> is null.</summary>
public sealed record SetFormatRequest(string? FormatKey);

/// <summary>One named format set (docs/api.md#format-sets, ADR 0053).</summary>
public sealed record FormatSetDto(
    string Key, string Name, bool IsDefault, bool IsActive,
    string DatePattern, string TimePattern, string DateTimePattern, string DecimalSeparator, string ThousandsSeparator,
    string CurrencySymbol, string CurrencyPosition, bool CurrencySpaced, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <param name="Key">Only used when creating: a key never changes.</param>
public sealed record SaveFormatSetRequest(
    string? Key, string? Name,
    string? DatePattern, string? TimePattern, string? DateTimePattern, string? DecimalSeparator, string? ThousandsSeparator,
    string? CurrencySymbol, string? CurrencyPosition, bool? CurrencySpaced);

/// <summary>
/// How dates, times, numbers and money are written (ADR 0049, ADR 0053). Administrators keep several named sets, one of them the default; a template or workflow
/// names one (or takes the default) and freezes a copy of it when a version is published, so a change affects only versions published afterwards. Every change is
/// audited with the old and new values. Sets are deactivated, never deleted.
/// </summary>
public sealed partial class FormatSettingsService(IVersoDbContext db, ICurrentUser user, TimeProvider clock)
{
    public const string EntityType = "FormatSettings";
    public const string KeyPattern = "^[a-z][a-z0-9-]{0,47}$";

    public static class Actions
    {
        public const string Changed = "FormatSettingsChanged";
        public const string Created = "FormatSetCreated";
        public const string DefaultChanged = "FormatSetDefaultChanged";
        public const string Deactivated = "FormatSetDeactivated";
        public const string Activated = "FormatSetActivated";
    }

    [GeneratedRegex(KeyPattern)]
    private static partial Regex KeyRegex();

    /// <summary>The default set now: what drafts without a choice, previews and test runs of such items use, and what publishing freezes for them.</summary>
    public static Task<FormatOptions> CurrentAsync(IVersoDbContext db, CancellationToken ct) => ResolveAsync(db, null, ct);

    /// <summary>
    /// The options of the set named <paramref name="key"/>, or of the default set when <paramref name="key"/> is null or names no set; the built-in
    /// defaults when there is no row at all.
    /// </summary>
    public static async Task<FormatOptions> ResolveAsync(IVersoDbContext db, string? key, CancellationToken ct)
    {
        string? value = null;
        if (key is not null)
        {
            value = await db.FormatSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync(ct);
        }

        value ??= await db.FormatSettings.AsNoTracking().Where(s => s.IsDefault).Select(s => s.Value).SingleOrDefaultAsync(ct);
        return FormatOptions.OrDefault(value);
    }

    /// <summary>Null when <paramref name="key"/> may be chosen for a template or workflow whose current choice is <paramref name="currentKey"/>.</summary>
    public static async Task<IReadOnlyDictionary<string, string[]>?> ValidateChoiceAsync(IVersoDbContext db, string? key, string? currentKey, CancellationToken ct)
    {
        if (key is null || key == currentKey)
        {
            return null;
        }

        var set = await db.FormatSettings.AsNoTracking().Where(s => s.Key == key).Select(s => new { s.IsActive }).FirstOrDefaultAsync(ct);
        var message = set is null ? "Unknown format." : set.IsActive ? null : "This format is deactivated.";
        return message is null ? null : new Dictionary<string, string[]> { ["formatKey"] = [message] };
    }

    // ---- The default set, as before there could be several (GET / PUT /api/v1/format-settings) ----

    public async Task<FormatSettingsDto> GetAsync(CancellationToken ct)
    {
        var row = await db.FormatSettings.AsNoTracking().SingleOrDefaultAsync(s => s.IsDefault, ct);
        return ToDto(FormatOptions.OrDefault(row?.Value), row?.UpdatedAt);
    }

    public async Task<Result<FormatSettingsDto>> UpdateAsync(UpdateFormatSettingsRequest request, CancellationToken ct)
    {
        var options = ReadOptions(request.DatePattern, request.TimePattern, request.DateTimePattern, request.DecimalSeparator, request.ThousandsSeparator,
            request.CurrencySymbol, request.CurrencyPosition, request.CurrencySpaced);
        if (FormatOptions.Validate(options) is { } errors)
        {
            return AppError.Validation(errors.ToDictionary(e => e.Key, e => e.Value));
        }

        var row = await db.FormatSettings.SingleOrDefaultAsync(s => s.IsDefault, ct);
        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = FormatSettings.Create(await NextIdAsync(ct), FormatSettings.DefaultKey, "Default", options.ToJson(), isDefault: true, user.Id, now);
            db.FormatSettings.Add(row);
            Audit(Actions.Changed, row.Id, now, new { from = FormatOptions.Default, to = options });
            await db.SaveChangesAsync(ct);
            return ToDto(options, now);
        }

        var before = FormatOptions.OrDefault(row.Value);
        if (before == options)
        {
            return ToDto(options, row.UpdatedAt); // nothing changed: no audit row
        }

        row.Update(row.Name, options.ToJson(), user.Id, now);
        Audit(Actions.Changed, row.Id, now, new { from = before, to = options });
        await db.SaveChangesAsync(ct);
        return ToDto(options, now);
    }

    // ---- The list of sets (/api/v1/format-sets) ----

    public async Task<IReadOnlyList<FormatSetDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.FormatSettings.AsNoTracking().OrderByDescending(s => s.IsDefault).ThenBy(s => s.Name).ToListAsync(ct);
        return [.. rows.Select(ToSetDto)];
    }

    public async Task<Result<FormatSetDto>> CreateAsync(SaveFormatSetRequest request, CancellationToken ct)
    {
        var key = request.Key?.Trim() ?? "";
        var errors = Check(request, out var options);
        if (!KeyRegex().IsMatch(key))
        {
            errors["key"] = ["Use lower-case letters, digits and -, starting with a letter (at most 48 characters)."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (await db.FormatSettings.AnyAsync(s => s.Key == key, ct))
        {
            return AppError.Conflict("format_set.key_taken", $"There is already a format with the key '{key}'.");
        }

        var now = clock.GetUtcNow();
        // The first set ever made is the default; otherwise a new set is an ordinary one.
        var isDefault = !await db.FormatSettings.AnyAsync(s => s.IsDefault, ct);
        var row = FormatSettings.Create(await NextIdAsync(ct), key, request.Name!.Trim(), options.ToJson(), isDefault, user.Id, now);
        db.FormatSettings.Add(row);
        Audit(Actions.Created, row.Id, now, new { key, name = row.Name, to = options });
        await db.SaveChangesAsync(ct);
        return ToSetDto(row);
    }

    public async Task<Result<FormatSetDto>> UpdateSetAsync(string key, SaveFormatSetRequest request, CancellationToken ct)
    {
        var errors = Check(request, out var options);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (await db.FormatSettings.SingleOrDefaultAsync(s => s.Key == key, ct) is not { } row)
        {
            return NotFound(key);
        }

        var before = FormatOptions.OrDefault(row.Value);
        var name = request.Name!.Trim();
        if (before != options || row.Name != name)
        {
            var now = clock.GetUtcNow();
            var oldName = row.Name;
            row.Update(name, options.ToJson(), user.Id, now);
            Audit(Actions.Changed, row.Id, now, new { key, from = before, to = options, fromName = oldName, toName = name });
            await db.SaveChangesAsync(ct);
        }

        return ToSetDto(row);
    }

    /// <summary>Makes <paramref name="key"/> the default set: what an item with no choice uses when it is published from now on.</summary>
    public async Task<Result<FormatSetDto>> SetDefaultAsync(string key, CancellationToken ct)
    {
        var rows = await db.FormatSettings.Where(s => s.Key == key || s.IsDefault).ToListAsync(ct);
        if (rows.SingleOrDefault(s => s.Key == key) is not { } row)
        {
            return NotFound(key);
        }

        if (!row.IsActive)
        {
            return AppError.Conflict("format_set.inactive", "A deactivated format can't be the default. Activate it first.");
        }

        if (!row.IsDefault)
        {
            var now = clock.GetUtcNow();
            var old = rows.SingleOrDefault(s => s.IsDefault);
            // The unique index allows one default: save the old one's change first, then the new one's.
            if (old is not null)
            {
                old.SetDefault(false, user.Id, now);
                await db.SaveChangesAsync(ct);
            }

            row.SetDefault(true, user.Id, now);
            Audit(Actions.DefaultChanged, row.Id, now, new { key, previous = old?.Key });
            await db.SaveChangesAsync(ct);
        }

        return ToSetDto(row);
    }

    public async Task<Result<FormatSetDto>> SetActiveAsync(string key, bool active, CancellationToken ct)
    {
        if (await db.FormatSettings.SingleOrDefaultAsync(s => s.Key == key, ct) is not { } row)
        {
            return NotFound(key);
        }

        if (!active && row.IsDefault)
        {
            return AppError.Conflict("format_set.is_default", "The default format can't be deactivated. Choose another default first.");
        }

        if (row.IsActive != active)
        {
            var now = clock.GetUtcNow();
            row.SetActive(active, user.Id, now);
            Audit(active ? Actions.Activated : Actions.Deactivated, row.Id, now, new { key });
            await db.SaveChangesAsync(ct);
        }

        return ToSetDto(row);
    }

    private async Task<int> NextIdAsync(CancellationToken ct) =>
        (await db.FormatSettings.AsNoTracking().MaxAsync(s => (int?)s.Id, ct) ?? 0) + 1;

    private static Dictionary<string, string[]> Check(SaveFormatSetRequest request, out FormatOptions options)
    {
        options = ReadOptions(request.DatePattern, request.TimePattern, request.DateTimePattern, request.DecimalSeparator, request.ThousandsSeparator,
            request.CurrencySymbol, request.CurrencyPosition, request.CurrencySpaced);
        var errors = FormatOptions.Validate(options)?.ToDictionary(e => e.Key, e => e.Value) ?? [];
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
        {
            errors["name"] = ["Give the format a name of 1–100 characters."];
        }

        return errors;
    }

    private static FormatOptions ReadOptions(
        string? date, string? time, string? dateTime, string? decimalSeparator, string? thousandsSeparator, string? symbol, string? position, bool? spaced) =>
        new(date ?? "", time ?? "", dateTime ?? "", decimalSeparator ?? "", thousandsSeparator ?? "", symbol ?? "", position ?? "", spaced ?? false);

    private void Audit(string action, int id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(CultureInfo.InvariantCulture), user.Id, user.Name, now,
            JsonSerializer.Serialize(details, JsonSerializerOptions.Web), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(string key) => AppError.NotFound("format_set.not_found", $"There is no format '{key}'.");

    private static FormatSettingsDto ToDto(FormatOptions o, DateTimeOffset? updatedAt) =>
        new(o.DatePattern, o.TimePattern, o.DateTimePattern, o.DecimalSeparator, o.ThousandsSeparator, o.CurrencySymbol, o.CurrencyPosition, o.CurrencySpaced, updatedAt);

    private static FormatSetDto ToSetDto(FormatSettings s)
    {
        var o = FormatOptions.OrDefault(s.Value);
        return new(s.Key, s.Name, s.IsDefault, s.IsActive, o.DatePattern, o.TimePattern, o.DateTimePattern, o.DecimalSeparator, o.ThousandsSeparator,
            o.CurrencySymbol, o.CurrencyPosition, o.CurrencySpaced, s.UpdatedAt, s.UpdatedBy);
    }
}
