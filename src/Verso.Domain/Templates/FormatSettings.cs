namespace Verso.Domain.Templates;

/// <summary>
/// A named set of format settings (ADR 0049, ADR 0053): the JSON of how dates, times, numbers and money are written. Several can exist, one is
/// the default (<see cref="IsDefault"/>); a template or workflow names one by <see cref="Key"/> and freezes a copy of it when a version is published.
/// No row at all means the built-in defaults. Values are checked by the service. Sets are deactivated, never deleted.
/// </summary>
public sealed class FormatSettings
{
    /// <summary>The id of the set that existed before there could be several (ADR 0049): its key is <see cref="DefaultKey"/>.</summary>
    public const int SingletonId = 1;

    public const string DefaultKey = "default";

    private FormatSettings() { } // EF Core

    public int Id { get; private set; }

    /// <summary>Stable key a template or workflow names, <c>^[a-z][a-z0-9-]{0,47}$</c>. Unique; never changes.</summary>
    public string Key { get; private set; } = DefaultKey;

    public string Name { get; private set; } = "Default";
    public string Value { get; private set; } = "";
    public bool IsDefault { get; private set; }
    public bool IsActive { get; private set; } = true;
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static FormatSettings Create(int id, string key, string name, string value, bool isDefault, string actor, DateTimeOffset now) =>
        new() { Id = id, Key = key, Name = name, Value = value, IsDefault = isDefault, UpdatedAt = now, UpdatedBy = actor };

    public void Update(string name, string value, string actor, DateTimeOffset now)
    {
        Name = name;
        Value = value;
        UpdatedAt = now;
        UpdatedBy = actor;
    }

    public void SetDefault(bool isDefault, string actor, DateTimeOffset now)
    {
        IsDefault = isDefault;
        UpdatedAt = now;
        UpdatedBy = actor;
    }

    public void SetActive(bool isActive, string actor, DateTimeOffset now)
    {
        IsActive = isActive;
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}
