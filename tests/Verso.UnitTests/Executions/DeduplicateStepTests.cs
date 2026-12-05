using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>The Deduplicate step's mode, the canonical text of a key value, its fingerprint and the retention (ADR 0033).</summary>
public sealed class DeduplicateStepTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("\"INV-1\"", "s:INV-1")]
    [InlineData("\" INV-1 \"", "s: INV-1 ")]
    [InlineData("100", "n:100")]
    [InlineData("100.50", "n:100.50")]
    [InlineData("true", "b:true")]
    [InlineData("false", "b:false")]
    public void Canonical_KeepsTheValueExactlyWithItsKind(string json, string expected) =>
        Assert.Equal(expected, DeduplicateStep.Canonical(Json(json)));

    [Theory]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("null")]
    public void Canonical_IsNullForAnythingButOneValue(string json) => Assert.Null(DeduplicateStep.Canonical(Json(json)));

    [Fact]
    public void Hash_Is64LowerCaseHex_AndTellsTextFromNumbers()
    {
        var text = DeduplicateStep.Hash(DeduplicateStep.Canonical(Json("\"1\""))!);
        var number = DeduplicateStep.Hash(DeduplicateStep.Canonical(Json("1"))!);

        Assert.Matches("^[0-9a-f]{64}$", text);
        Assert.NotEqual(text, number);
        Assert.Equal(text, DeduplicateStep.Hash("s:1"));
    }

    [Theory]
    [InlineData("{}", DeduplicateStep.ModeSimulated)]
    [InlineData("{\"mode\":\"simulated\"}", DeduplicateStep.ModeSimulated)]
    [InlineData("{\"mode\":\"real\"}", DeduplicateStep.ModeReal)]
    [InlineData("{\"mode\":\"\"}", DeduplicateStep.ModeSimulated)]
    public void Mode_IsSimulatedUnlessReal(string config, string expected) => Assert.Equal(expected, DeduplicateStep.Mode(Json(config)));

    [Theory]
    [InlineData("1d", 1)]
    [InlineData("7d", 7)]
    [InlineData("30d", 30)]
    [InlineData("90d", 90)]
    [InlineData("", 30)]
    [InlineData("5y", 30)]
    public void Retention_ReadsTheChoice_Default30Days(string key, int days) =>
        Assert.Equal(TimeSpan.FromDays(days), DeduplicateStep.Retention(key));
}
