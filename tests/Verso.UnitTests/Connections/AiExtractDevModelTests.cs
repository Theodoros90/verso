using Verso.Application.Connections;

namespace Verso.UnitTests.Connections;

/// <summary>The Development-only local model server of the Extract fields step (ADR 0027 addendum 1): loopback http(s) only, never outside Development.</summary>
public sealed class AiExtractDevModelTests
{
    [Theory]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1")]
    [InlineData("http://127.0.0.1:8080/v1/", "http://127.0.0.1:8080/v1")]
    [InlineData("https://localhost/v1", "https://localhost/v1")]
    [InlineData("http://[::1]:11434/v1", "http://[::1]:11434/v1")]
    public void A_loopback_address_in_development_is_used(string url, string expected)
    {
        var (model, problem) = AiExtractDevModel.Create(url, isDevelopment: true);

        Assert.Null(problem);
        Assert.Equal(expected, model!.BaseUrl.ToString().TrimEnd('/'));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_means_off_in_any_environment(string? url)
    {
        Assert.Equal((null, null), AiExtractDevModel.Create(url, isDevelopment: true));
        Assert.Equal((null, null), AiExtractDevModel.Create(url, isDevelopment: false));
    }

    [Fact]
    public void Set_outside_development_is_an_error()
    {
        var (model, problem) = AiExtractDevModel.Create("http://localhost:11434/v1", isDevelopment: false);

        Assert.Null(model);
        Assert.Contains("only allowed in the Development environment", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://ai.bank.internal/v1")]
    [InlineData("http://192.168.10.1:11434/v1")]
    [InlineData("http://localhost.evil.example/v1")]
    [InlineData("http://127.0.0.2:11434/v1")]
    [InlineData("ftp://localhost/v1")]
    [InlineData("http://user:pw@localhost:11434/v1")]
    [InlineData("http://localhost:11434/v1?x=1")]
    [InlineData("localhost:11434")]
    public void Anything_but_a_plain_loopback_address_is_refused(string url)
    {
        var (model, problem) = AiExtractDevModel.Create(url, isDevelopment: true);

        Assert.Null(model);
        Assert.Contains("localhost, 127.0.0.1 or [::1]", problem, StringComparison.Ordinal);
    }
}
