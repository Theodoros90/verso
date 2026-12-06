using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

public sealed class WaitEventStepTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Theory]
    [InlineData("""{ "mode": "real" }""", "real")]
    [InlineData("""{ "mode": "simulated" }""", "simulated")]
    [InlineData("""{ "event": "signature.completed" }""", "simulated")] // saved before ADR 0036
    [InlineData("""{ "mode": "nonsense" }""", "simulated")]
    public void Mode_IsRealOnlyWhenTheStepSaysSo(string config, string mode) =>
        Assert.Equal(mode, WaitEventStep.Mode(Json(config)));

    [Fact]
    public void KeyHash_IsTheDeduplicateFingerprintOfTheValue()
    {
        Assert.Equal(DeduplicateStep.Hash("s:DOC-1"), WaitEventStep.KeyHash(Json("\"DOC-1\"")));
        Assert.Equal(DeduplicateStep.Hash("n:42"), WaitEventStep.KeyHash(Json("42")));
        Assert.NotEqual(WaitEventStep.KeyHash(Json("\"1\"")), WaitEventStep.KeyHash(Json("1"))); // text and number differ
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[1]")]
    [InlineData("""{ "a": 1 }""")]
    public void KeyHash_IsNullForAValueThatIsNotASingleValue(string value) =>
        Assert.Null(WaitEventStep.KeyHash(Json(value)));

    [Fact]
    public void KeyHash_IsNullForTextLongerThanAnEventMayCarry()
    {
        Assert.NotNull(WaitEventStep.KeyHash(Json($"\"{new string('k', WaitEventStep.MaxKeyLength)}\"")));
        Assert.Null(WaitEventStep.KeyHash(Json($"\"{new string('k', WaitEventStep.MaxKeyLength + 1)}\"")));
        Assert.True(WaitEventStep.IsTooLong(Json($"\"{new string('k', WaitEventStep.MaxKeyLength + 1)}\"")));
        Assert.False(WaitEventStep.IsTooLong(Json("12345")));
    }

    [Theory]
    [InlineData("1h", 1)]
    [InlineData("24h", 24)]
    [InlineData("7d", 168)]
    [InlineData("30d", 720)]
    [InlineData("unknown", 168)] // the catalog's default, 7 days
    public void MaxWait_FollowsTheSetting(string key, int hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), WaitEventStep.MaxWait(key));

    [Theory]
    [InlineData("""{ "status": "completed" }""", true)]
    [InlineData("""{}""", true)]
    [InlineData("[1]", false)]   // an object only
    [InlineData("\"text\"", false)]
    public void Data_MustBeAnObject(string data, bool ok) =>
        Assert.Equal(ok, WaitEventStep.DataProblem(Json(data)) is null);

    [Fact]
    public void Data_IsAtMost16KB()
    {
        var big = Json($$"""{ "text": "{{new string('x', WaitEventStep.MaxDataBytes)}}" }""");
        Assert.NotNull(WaitEventStep.DataProblem(big));
    }
}
