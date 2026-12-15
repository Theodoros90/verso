namespace Verso.Domain.Templates;

/// <summary>
/// The workspace's format settings (ADR 0049): one row, id <see cref="SingletonId"/>, holding the JSON of how dates, times, numbers and money
/// are written. Template and workflow versions copy it when they are published. No row means the defaults. Values are checked by the service.
/// </summary>
public sealed class FormatSettings
{
    public const int SingletonId = 1;

    private FormatSettings() { } // EF Core

    public int Id { get; private set; }
    public string Value { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static FormatSettings Create(string value, string actor, DateTimeOffset now) =>
        new() { Id = SingletonId, Value = value, UpdatedAt = now, UpdatedBy = actor };

    public void Update(string value, string actor, DateTimeOffset now)
    {
        Value = value;
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}
