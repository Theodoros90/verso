using System.Text.Json;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Executions;

/// <summary>Which steps a designer's test run simulates (ADR 0047) and which output they take.</summary>
public sealed class TestRunStepTests
{
    private static JsonElement Config(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly JsonElement Empty = Config("{}");

    [Theory]
    [InlineData(NodeCatalog.SendEmail, "sent")]
    [InlineData(NodeCatalog.SendSms, "sent")]
    [InlineData(NodeCatalog.WriteDatabase, "written")]
    [InlineData(NodeCatalog.PrintQueue, "queued")]
    [InlineData(NodeCatalog.PrintDocument, "success")]
    [InlineData(NodeCatalog.ApprovalStep, "approved")]
    [InlineData(NodeCatalog.HumanReviewStep, "approved")]
    [InlineData(NodeCatalog.Deduplicate, "unique")]
    [InlineData(NodeCatalog.WaitEvent, "received")]
    [InlineData(NodeCatalog.WriteMetadata, "written")]
    public void StepsThatSendWriteOrWait_AreSimulated_AndTakeTheirMainOutput(string type, string port)
    {
        Assert.True(TestRunStep.Simulates(isTest: true, type, Empty));
        Assert.Equal(port, TestRunStep.Port(type, Empty));
    }

    [Fact]
    public void Archive_IsSimulated_AndEndsThePath()
    {
        Assert.True(TestRunStep.Simulates(isTest: true, NodeCatalog.Archive, Empty));
        Assert.Null(TestRunStep.Port(NodeCatalog.Archive, Empty));
    }

    [Fact]
    public void ARealRun_SimulatesNothing()
    {
        foreach (var type in TestRunStep.Simulated.Keys)
        {
            Assert.False(TestRunStep.Simulates(isTest: false, type, Empty));
        }
    }

    [Theory]
    [InlineData(NodeCatalog.Validate)]
    [InlineData(NodeCatalog.GeneratePdf)]
    [InlineData(NodeCatalog.QueryDatabase)]
    [InlineData(NodeCatalog.FetchApi)]
    [InlineData(NodeCatalog.LookupEnrich)]
    [InlineData(NodeCatalog.AiExtract)]
    public void StepsThatOnlyReadOrRender_RunForReal(string type) =>
        Assert.False(TestRunStep.Simulates(isTest: true, type, Empty));

    [Fact]
    public void AStoredProcedure_IsSimulatedOnlyWhenItChangesData()
    {
        Assert.True(TestRunStep.Simulates(isTest: true, NodeCatalog.CallProcedure, Config("""{ "effect": "changes" }""")));
        Assert.Equal(StoredProcedureStep.Done, TestRunStep.Port(NodeCatalog.CallProcedure, Config("""{ "effect": "changes" }""")));
        Assert.False(TestRunStep.Simulates(isTest: true, NodeCatalog.CallProcedure, Config("""{ "effect": "reads" }""")));
    }

    [Fact]
    public void TheResult_SaysItWasATest_AndHoldsNoSettingOrValue()
    {
        var json = JsonSerializer.Serialize(TestRunStep.Result(NodeCatalog.SendEmail));

        Assert.Contains("\"simulated\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"test\":true", json, StringComparison.Ordinal);
        Assert.Contains("not sent", json, StringComparison.Ordinal);
    }
}
