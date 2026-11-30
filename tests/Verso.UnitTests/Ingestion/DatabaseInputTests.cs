using System.Text.Json;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Ingestion;

/// <summary>The Database query input's settings, run keys and key values (ADR 0025).</summary>
public sealed class DatabaseInputTests
{
    private static JsonElement Config(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("""{ "connection": "", "conn": "Core banking", "query": "SELECT 1", "params": "{}" }""")]
    [InlineData("""{ "conn": "Core banking", "query": "SELECT 1", "params": "{}" }""")]
    [InlineData("""{ "connection": "   " }""")]
    public void Parse_IsNullWithoutAConnection_TheStepIsSimulated(string json) => Assert.Null(DatabaseInputSettings.Parse(Config(json)));

    [Fact]
    public void Parse_ReadsTheSettingsWithDefaults()
    {
        var settings = DatabaseInputSettings.Parse(Config("""{ "connection": "core-db", "sql": " SELECT id FROM t ", "keyColumn": "id", "cron": "*/5 * * * *" }"""))!;
        Assert.Equal("core-db", settings.Connection);
        Assert.Equal("SELECT id FROM t", settings.Sql);
        Assert.Equal("id", settings.KeyColumn);
        Assert.Equal("UTC", settings.TimeZone);
        Assert.Equal(DatabaseInputSettings.DefaultMaxRows, settings.MaxRows);
        Assert.Equal(DatabaseInputSettings.DefaultTimeoutSeconds, settings.TimeoutSeconds);
        Assert.Equal("*/5 * * * * | UTC", settings.Schedule);
    }

    [Fact]
    public void RunKey_IsStableShortAndNamesNothing()
    {
        var key = DatabaseInputKeys.RunKey("core-db", "id", "C-000042");
        Assert.StartsWith("dbrow:", key, StringComparison.Ordinal);
        Assert.Equal("dbrow:".Length + 32, key.Length);
        Assert.Equal(key, DatabaseInputKeys.RunKey("core-db", "id", "C-000042"));
        Assert.NotEqual(key, DatabaseInputKeys.RunKey("core-db", "id", "C-000043"));
        Assert.NotEqual(key, DatabaseInputKeys.RunKey("other-db", "id", "C-000042"));
        Assert.NotEqual(key, DatabaseInputKeys.RunKey("core-db", "customer_id", "C-000042"));
        Assert.DoesNotContain("C-000042", key, StringComparison.Ordinal);
    }

    public static TheoryData<object?, string?> KeyValues => new()
    {
        { "C-1", "C-1" },
        { 42, "42" },
        { 42L, "42" },
        { (short)7, "7" },
        { 12.50m, "12.50" },
        { Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"), "6f9619ff-8b86-d011-b42d-00c04fc964ff" },
        { new DateTime(2026, 11, 29, 8, 30, 0, DateTimeKind.Unspecified), "2026-11-29T08:30:00.0000000" },
        { null, null },
        { "", null },
        { new string('x', DatabaseInputKeys.MaxKeyLength + 1), null },
        { true, null },
        { 1.5d, null },          // a float isn't a stable key
        { new byte[] { 1, 2 }, null },
    };

    [Theory]
    [MemberData(nameof(KeyValues))]
    public void KeyText_AcceptsStableScalarsOnly(object? value, string? expected) => Assert.Equal(expected, DatabaseInputKeys.Text(value));
}
