using System.Text.Json;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>The three-way merge of Wait for branches (ADR 0038).</summary>
public sealed class BranchMergeTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static BranchMerge.Result Merge(string @base, string a, string b) => BranchMerge.Run(J(@base), J(a), J(b));

    private static void AssertJson(string expected, JsonElement? actual) =>
        Assert.True(actual is { } a && JsonElement.DeepEquals(J(expected), a), $"Expected {expected}, got {actual?.GetRawText() ?? "null"}");

    [Fact]
    public void ValuesAddedOnEachPath_AreBothKept()
    {
        var r = Merge("""{ "id": 1 }""", """{ "id": 1, "account": { "no": "A1" } }""", """{ "id": 1, "rates": [1, 2] }""");

        AssertJson("""{ "id": 1, "account": { "no": "A1" }, "rates": [1, 2] }""", r.Data);
        Assert.Equal(["account"], r.FromA);
        Assert.Empty(r.Conflicts);
    }

    [Fact]
    public void DifferentFieldsOfTheSameObject_AreMergedFieldByField()
    {
        var r = Merge(
            """{ "customer": { "name": "Kestrel" } }""",
            """{ "customer": { "name": "Kestrel", "segment": "SME" } }""",
            """{ "customer": { "name": "KESTREL" } }""");

        AssertJson("""{ "customer": { "name": "KESTREL", "segment": "SME" } }""", r.Data);
        Assert.Equal(["customer.segment"], r.FromA);
    }

    [Fact]
    public void AnObjectAddedOnBothPaths_IsMergedAsIfTheBaseWereEmpty()
    {
        var r = Merge("""{}""", """{ "x": { "a": 1 } }""", """{ "x": { "b": 2 } }""");

        AssertJson("""{ "x": { "b": 2, "a": 1 } }""", r.Data);
    }

    [Fact]
    public void TheSameChangeOnBothPaths_IsNotAConflict()
    {
        var r = Merge("""{ "n": 1 }""", """{ "n": 2 }""", """{ "n": 2 }""");

        AssertJson("""{ "n": 2 }""", r.Data);
        Assert.Empty(r.FromA);
    }

    [Theory]
    [InlineData("""{ "n": 1 }""", """{ "n": 2 }""", """{ "n": 3 }""", "n")]                            // two scalars
    [InlineData("""{ "l": [1] }""", """{ "l": [1, 2] }""", """{ "l": [1, 3] }""", "l")]                 // lists are taken whole
    [InlineData("""{ "c": { "n": 1 } }""", """{ "c": { "n": 2 } }""", """{ "c": { "n": 3 } }""", "c.n")] // nested
    [InlineData("""{ "c": { "n": 1 } }""", """{ "c": "text" }""", """{ "c": { "n": 2 } }""", "c")]     // object against a scalar
    [InlineData("""{ "n": 1 }""", """{}""", """{ "n": 2 }""", "n")]                                     // removed against changed
    [InlineData("""{ "n": null }""", """{}""", """{ "n": 2 }""", "n")]                                  // null is a value, not a missing property
    public void DifferentChangesToTheSameValue_Conflict(string @base, string a, string b, string path)
    {
        var r = Merge(@base, a, b);

        Assert.Null(r.Data);
        Assert.Equal([path], r.Conflicts);
    }

    [Fact]
    public void ARemovalOnOnePath_SurvivesWhenTheOtherLeftTheValueAlone()
    {
        var r = Merge("""{ "a": 1, "b": 2 }""", """{ "b": 2 }""", """{ "a": 1, "b": 2, "c": 3 }""");

        AssertJson("""{ "b": 2, "c": 3 }""", r.Data);
        Assert.Equal(["a"], r.FromA);
    }

    [Fact]
    public void NumbersAreComparedAsJson_SoTheSameNumberWrittenDifferentlyIsEqual()
    {
        var r = Merge("""{ "n": 1 }""", """{ "n": 2.0 }""", """{ "n": 2 }""");

        Assert.NotNull(r.Data);
        Assert.Empty(r.Conflicts);
    }

    [Fact]
    public void ConflictsAreAllListed_ByPathOnly()
    {
        var r = Merge("""{ "x": 1, "y": 1 }""", """{ "x": 2, "y": 2 }""", """{ "x": "secret-b", "y": 3 }""");

        Assert.Equal(["x", "y"], r.Conflicts);
        Assert.DoesNotContain(r.Conflicts, c => c.Contains("secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "name": "Both paths done", "data": "merge" }""", "merge")]
    [InlineData("""{ "name": "Both paths done", "data": "branch-b" }""", "branch-b")]
    [InlineData("""{ "name": "Both paths done" }""", "branch-b")] // a step saved before ADR 0038
    [InlineData("""{ "data": 1 }""", "branch-b")]
    [InlineData("""null""", "branch-b")]
    public void Mode_DefaultsToBranchB(string config, string expected) => Assert.Equal(expected, BranchMerge.Mode(J(config)));
}
