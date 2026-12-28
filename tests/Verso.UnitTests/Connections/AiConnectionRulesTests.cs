using System.Net;
using Verso.Application.Connections;

namespace Verso.UnitTests.Connections;

/// <summary>AI connections (ADR 0087): which addresses are inside the bank, which belong to a provider, and the Worker's settings.</summary>
public sealed class AiConnectionRulesTests
{
    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("fd12::1", true)]
    [InlineData("203.0.113.9", true)] // listed
    [InlineData("::ffff:203.0.113.9", true)]
    [InlineData("203.0.114.9", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public void Only_private_and_listed_addresses_are_internal(string address, bool expected) =>
        Assert.Equal(expected, AiNetworks.IsInternal(IPAddress.Parse(address), [IPNetwork.Parse("203.0.113.0/24")]));

    [Theory]
    [InlineData(AiProviders.AzureOpenAi, "bank-ai.openai.azure.com", true)]
    [InlineData(AiProviders.AzureOpenAi, "bank-ai.services.ai.azure.com", true)]
    [InlineData(AiProviders.AzureOpenAi, "bank-ai.cognitiveservices.azure.com", false)]
    [InlineData(AiProviders.AzureOpenAi, "https://bank-ai.openai.azure.com", false)]
    [InlineData(AiProviders.AzureOpenAi, "a.b.openai.azure.com", false)]
    [InlineData(AiProviders.AzureOpenAi, "bank-ai.openai.azure.com.evil.example", false)]
    [InlineData(AiProviders.AzureOpenAi, "bank-ai.openai.azure.com/x", false)]
    [InlineData(AiProviders.AzureOpenAi, "bank-ai.openai.azure.com\n", false)]
    [InlineData(AiProviders.SelfHosted, "https://ai.bank.internal/v1", true)]
    [InlineData(AiProviders.SelfHosted, "https://eu.api.openai.com/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://api.anthropic.com/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://aiplatform.eu.rep.googleapis.com/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://generativelanguage.googleapis.com/v1beta/openai", false)]
    [InlineData(AiProviders.SelfHosted, "https://bedrock-runtime.eu-central-1.amazonaws.com", false)]
    [InlineData(AiProviders.SelfHosted, "https://vpce-1.bedrock-runtime.eu-central-1.vpce.amazonaws.com", false)]
    [InlineData(AiProviders.SelfHosted, "https://bedrock-mantle.eu-central-1.api.aws/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://internal-llm.eu-central-1.elb.amazonaws.com/v1", true)] // the bank's own server on AWS
    [InlineData(AiProviders.OpenAi, "eu", true)]
    [InlineData(AiProviders.OpenAi, "https://api.openai.com", false)]
    [InlineData(AiProviders.Anthropic, "us", true)]
    [InlineData(AiProviders.Anthropic, "eu", false)] // Anthropic doesn't offer it
    [InlineData(AiProviders.GoogleGemini, "global", true)]
    [InlineData(AiProviders.GoogleGemini, "europe-west4", false)]
    [InlineData(AiProviders.AwsBedrock, "eu-central-1", true)]
    [InlineData(AiProviders.AwsBedrock, "us-gov-west-1", true)]
    [InlineData(AiProviders.AwsBedrock, "cn-north-1", false)]
    [InlineData(AiProviders.AwsBedrock, "eu-central-1.evil.example/x-1", false)]
    [InlineData(AiProviders.AwsBedrock, "eu-central-1\n", false)]
    [InlineData(AiProviders.SelfHosted, "http://ai.bank.internal/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://bank-ai.openai.azure.com/openai/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://BANK-AI.OpenAI.Azure.com./openai/v1", false)]
    public void Each_provider_takes_only_its_own_addresses(string provider, string address, bool valid) =>
        Assert.Equal(valid, AiProviders.IsValidAddress(provider, address));

    [Theory]
    [InlineData(AiProviders.OpenAi, "eu", "https://eu.api.openai.com/v1", "Europe")]
    [InlineData(AiProviders.OpenAi, "us", "https://us.api.openai.com/v1", "United States")]
    [InlineData(AiProviders.OpenAi, "global", "https://api.openai.com/v1", "Worldwide")]
    [InlineData(AiProviders.Anthropic, "us", "https://api.anthropic.com/v1", "United States")]
    [InlineData(AiProviders.Anthropic, "global", "https://api.anthropic.com/v1", "Worldwide")]
    [InlineData(AiProviders.GoogleGemini, "eu", "https://aiplatform.eu.rep.googleapis.com/v1", "EU")]
    [InlineData(AiProviders.GoogleGemini, "us", "https://aiplatform.us.rep.googleapis.com/v1", "United States")]
    [InlineData(AiProviders.GoogleGemini, "global", "https://aiplatform.googleapis.com/v1", "Worldwide")]
    [InlineData(AiProviders.AwsBedrock, "eu-central-1", "https://bedrock-runtime.eu-central-1.amazonaws.com", "eu-central-1")]
    public void A_location_gives_the_host_and_where_data_is_processed(string provider, string location, string url, string processed)
    {
        Assert.Equal(url, AiProviders.BaseUrl(provider, location));
        Assert.Equal(processed, AiProviders.ProcessingLocation(provider, location, "amazon.nova-pro-v1:0", ""));
        Assert.True(AiProviders.IsCloudHost(new Uri(url).Host));
    }

    [Theory]
    [InlineData("eu-central-1", "eu.anthropic.claude-sonnet-5-6", "EU")]
    [InlineData("eu-central-1", "meta.llama3-3-70b-instruct-v1:0", "eu-central-1")]
    [InlineData("eu-central-1", "global.anthropic.claude-sonnet-5-6", "Worldwide")]
    [InlineData("eu-central-1", "us.anthropic.claude-sonnet-5-6", null)]
    [InlineData("eu-central-1", "apac.amazon.nova-pro-v1:0", null)]
    [InlineData("eu-central-1", "arn:aws:bedrock:us-east-1:123456789012:inference-profile/x.y", null)]
    [InlineData("eu-central-1", "a../../x", null)]
    [InlineData("us-east-1", "us.anthropic.claude-sonnet-5-6", "AWS area us")]
    public void A_bedrock_id_says_where_it_is_processed_and_another_area_is_refused_in_europe(string region, string model, string? processed)
    {
        Assert.Equal(processed is null, AiProviders.ModelProblem(AiProviders.AwsBedrock, region, model) is not null);
        if (processed is not null)
        {
            Assert.Equal(processed, AiProviders.ProcessingLocation(AiProviders.AwsBedrock, region, model, ""));
        }
    }

    [Theory]
    [InlineData("gemini-2.5-flash", true)]
    [InlineData("../../other", false)]
    [InlineData("a/b", false)]
    [InlineData("a:b", false)]
    public void A_gemini_model_is_one_piece_of_the_path(string model, bool valid) =>
        Assert.Equal(valid, AiProviders.ModelProblem(AiProviders.GoogleGemini, "eu", model) is null);

    [Fact]
    public void Only_azure_is_approved_until_others_are_listed()
    {
        Assert.Equal([AiProviders.AzureOpenAi], AiConnectionOptions.Create("true", []).CloudProviders);
        Assert.Equal([AiProviders.OpenAi, AiProviders.AwsBedrock], AiConnectionOptions.Create("true", [], ["openai", " aws-bedrock ", ""]).CloudProviders);
        Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create("true", [], ["gemini"]));
        Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create("true", [], [AiProviders.SelfHosted]));
    }

    [Fact]
    public void Settings_are_off_by_default_and_a_mistake_stops_the_start()
    {
        var none = AiConnectionOptions.Create(null, []);
        Assert.False(none.CloudEnabled);
        Assert.Empty(none.InternalNetworks);

        var set = AiConnectionOptions.Create("true", ["203.0.113.0/24", " 2001:db8::/32 "]);
        Assert.True(set.CloudEnabled);
        Assert.Equal(2, set.InternalNetworks.Count);

        Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create("yes", []));
        Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create(null, ["203.0.113"]));
        Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create(null, ["0.0.0.0/0"]));
        Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create(null, ["::/0"]));
    }
}
