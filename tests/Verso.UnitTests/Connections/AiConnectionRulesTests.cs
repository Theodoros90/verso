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
    [InlineData(AiProviders.SelfHosted, "http://ai.bank.internal/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://bank-ai.openai.azure.com/openai/v1", false)]
    [InlineData(AiProviders.SelfHosted, "https://BANK-AI.OpenAI.Azure.com./openai/v1", false)]
    public void Each_provider_takes_only_its_own_addresses(string provider, string address, bool valid) =>
        Assert.Equal(valid, AiProviders.IsValidAddress(provider, address));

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
