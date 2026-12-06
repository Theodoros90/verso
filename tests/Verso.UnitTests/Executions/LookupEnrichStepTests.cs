using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>The Lookup / enrich step's source, table and column names, generated SELECT and nested result field (ADR 0032).</summary>
public sealed class LookupEnrichStepTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void BuildSql_WritesOneSelectWithTheKeyAsAParameter()
    {
        Assert.Equal("SELECT Name, Email FROM dbo.Customers WHERE CustomerId = @key",
            LookupEnrichStep.BuildSql("dbo.Customers", "CustomerId", ["Name", "Email"]));
    }

    [Theory]
    [InlineData("Customers")]
    [InlineData("dbo.Customers")]
    [InlineData("_tmp1.customer_view")]
    public void ValidateTable_AcceptsANameOrSchemaDotName(string table) => Assert.Null(LookupEnrichStep.ValidateTable(table));

    [Theory]
    [InlineData("")]
    [InlineData("dbo.x.y")]
    [InlineData("Cust omers")]
    [InlineData("[Customers]")]
    [InlineData("x;drop")]
    [InlineData("1abc")]
    [InlineData("dbo.")]
    public void ValidateTable_RefusesAnythingElse(string table) => Assert.NotNull(LookupEnrichStep.ValidateTable(table));

    [Fact]
    public void ValidateTable_RefusesANameLongerThan128()
    {
        Assert.Null(LookupEnrichStep.ValidateTable(new string('a', 128)));
        Assert.NotNull(LookupEnrichStep.ValidateTable(new string('a', 129)));
    }

    [Theory]
    [InlineData("CustomerId", true)]
    [InlineData("customer_id", true)]
    [InlineData("dbo.CustomerId", false)]
    [InlineData("a-b", false)]
    [InlineData("", false)]
    public void ValidateColumn_AcceptsOneIdentifier(string column, bool valid) => Assert.Equal(valid, LookupEnrichStep.ValidateColumn(column) is null);

    [Fact]
    public void ParseColumns_ReadsCommasAndLines()
    {
        var (columns, problem) = LookupEnrichStep.ParseColumns("Name, Email\nSegment\r\n");

        Assert.Null(problem);
        Assert.Equal(["Name", "Email", "Segment"], columns);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" , ")]
    [InlineData("name, Name")]
    [InlineData("a-b")]
    public void ParseColumns_ReportsAProblem(string text) => Assert.NotNull(LookupEnrichStep.ParseColumns(text).Problem);

    [Fact]
    public void ParseColumns_AllowsAtMost50()
    {
        Assert.Null(LookupEnrichStep.ParseColumns(string.Join(",", Enumerable.Range(1, 50).Select(i => $"c{i}"))).Problem);
        Assert.NotNull(LookupEnrichStep.ParseColumns(string.Join(",", Enumerable.Range(1, 51).Select(i => $"c{i}"))).Problem);
    }

    [Theory]
    [InlineData("{}", "none")]
    [InlineData("""{ "source": "x" }""", "none")]
    [InlineData("""{ "source": "database" }""", "database")]
    [InlineData("""{ "source": "api" }""", "api")]
    public void Source_IsNoneUnlessDatabaseOrApi(string config, string expected) => Assert.Equal(expected, LookupEnrichStep.Source(Json(config)));

    [Fact]
    public void WithValue_SetsANestedField_ReplacingAScalarInTheWay()
    {
        var data = LookupEnrichStep.WithValue(Json("""{ "customer": "text", "keep": 1 }"""), "customer.profile", JsonNode.Parse("""{ "name": "A" }"""));

        Assert.Equal("""{"customer":{"profile":{"name":"A"}},"keep":1}""", data.GetRawText());
    }

    [Fact]
    public void WithValue_CanSetNull()
    {
        var data = LookupEnrichStep.WithValue(Json("""{ "customer": { "id": 1 } }"""), "customer.profile", null);

        Assert.Equal("""{"customer":{"id":1,"profile":null}}""", data.GetRawText());
    }

    [Fact]
    public void WithValue_FailsWhenTheDataIsNotARecord()
    {
        var ex = Assert.Throws<StepException>(() => LookupEnrichStep.WithValue(Json("[]"), "a", null));

        Assert.Equal("lookup.data_not_object", ex.Code);
        Assert.False(ex.Retryable);
    }
}
