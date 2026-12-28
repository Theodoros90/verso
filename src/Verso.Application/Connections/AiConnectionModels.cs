using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Verso.Application.Connections;

/// <summary>One approved model. <paramref name="Name"/>: the name the server knows (Azure: the deployment name). <paramref name="Kind"/>: <c>standard</c> or <c>reasoning</c>.</summary>
public sealed record AiModelDto(string Name, string Label, string Kind);

public sealed record AiConnectionWorkflowDto(Guid Id, string Key, string Name);

/// <summary>
/// Creates or updates an AI connection (ADR 0087). <see cref="Key"/> and <see cref="Provider"/> are used on create only. <see cref="Secret"/>: null keeps the
/// stored one, a value replaces it; <see cref="ClearSecret"/> removes it. Permissions left out get the provider's default on create (self-hosted: everything,
/// cloud: nothing) and keep the saved value on update.
/// </summary>
public sealed record SaveAiConnectionRequest(
    string? Key, string? Name, string? Provider, string? Address, string? AuthType, string? TenantId, string? ClientId, string? Secret, bool? ClearSecret,
    IReadOnlyList<AiModelDto>? Models, string? ProcessingLocation, bool? AllWorkflows, IReadOnlyList<Guid>? WorkflowIds, bool? AllowMappings, bool? AllowAssistant);

/// <summary>An AI connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record AiConnectionDto(
    Guid Id, string Key, string Name, string Provider, string Address, string AuthType, string TenantId, string ClientId, bool HasSecret,
    IReadOnlyList<AiModelDto> Models, string ProcessingLocation, bool AllWorkflows, IReadOnlyList<AiConnectionWorkflowDto> Workflows, bool AllowMappings,
    bool AllowAssistant, bool IsActive, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>What the designer needs to pick a connection and a model, and to warn when a workflow may not use it. Never the address or the sign-in.</summary>
public sealed record AiConnectionOptionDto(
    string Key, string Name, string Provider, IReadOnlyList<AiModelDto> Models, bool AllWorkflows, IReadOnlyList<Guid> WorkflowIds, bool AllowsMappings);

public sealed record RequestAiConnectionTestRequest(string? Model);

/// <summary>The state of a test. Never carries the model's answer, the address or a secret.</summary>
public sealed record AiConnectionTestDto(
    Guid Id, string ConnectionKey, string Model, string Status, string? Code, string? Message, int? ElapsedMs, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

public interface IAiConnectionTestJobs
{
    void Enqueue(Guid testId);
}

public static class AiConnectionContexts
{
    public static string For(string key) => $"ai-connection:{key}";
}

/// <summary>Worker settings (ADR 0087): whether bank data may go to a cloud provider at all, and the bank's internal networks that use public addresses.</summary>
public sealed class AiConnectionOptions
{
    public const string Section = "AiConnections";
    public bool CloudEnabled { get; set; }
    public IReadOnlyList<IPNetwork> InternalNetworks { get; set; } = [];

    /// <summary>Reads the section. A network that can't be read is an error: ignoring it would silently change where data may go.</summary>
    public static AiConnectionOptions Create(string? cloudEnabled, IEnumerable<string> networks)
    {
        var cloud = false;
        if (!string.IsNullOrWhiteSpace(cloudEnabled) && !bool.TryParse(cloudEnabled, out cloud))
        {
            throw new InvalidOperationException($"{Section}:{nameof(CloudEnabled)} must be true or false.");
        }

        var parsed = new List<IPNetwork>();
        foreach (var text in networks.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            if (!IPNetwork.TryParse(text.Trim(), out var network) || network.PrefixLength == 0)
            {
                throw new InvalidOperationException($"{Section}:{nameof(InternalNetworks)} has '{text}', which is not a network such as 203.0.113.0/24.");
            }

            parsed.Add(network);
        }

        return new AiConnectionOptions { CloudEnabled = cloud, InternalNetworks = parsed };
    }
}

/// <summary>The providers, their sign-in types and addresses.</summary>
public static partial class AiProviders
{
    public const string SelfHosted = "self-hosted";
    public const string AzureOpenAi = "azure-openai";
    public static readonly IReadOnlyList<string> All = [SelfHosted, AzureOpenAi];

    public const string None = "none";
    public const string Bearer = "bearer";
    public const string ApiKey = "api-key";
    public const string Entra = "entra";

    public const string Standard = "standard";
    public const string Reasoning = "reasoning";

    public const int MaxModels = 20;
    public const int MaxWorkflows = 50;

    /// <summary>Azure's host endings. The third is another name of the same resources: a self-hosted connection may not name one, whatever address it has.</summary>
    private static readonly string[] AzureHostEndings = [".openai.azure.com", ".services.ai.azure.com", ".cognitiveservices.azure.com"];

    public static bool IsCloud(string provider) => provider != SelfHosted;

    public static IReadOnlyList<string> AuthTypes(string provider) => provider == AzureOpenAi ? [ApiKey, Entra] : [None, Bearer, ApiKey];

    public static bool IsAzureHost(string? host) => host is not null && AzureHostEndings.Any(e => host.TrimEnd('.').EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>One resource name and one of the two endings Microsoft documents for the v1 API; nothing else, so the host can't be another service.</summary>
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\.(openai|services\.ai)\.azure\.com\z", RegexOptions.CultureInvariant)]
    public static partial Regex AzureAddress();

    /// <summary>The API root the chat path is added to.</summary>
    public static string BaseUrl(string provider, string address) => provider == AzureOpenAi ? $"https://{address}/openai/v1" : address;

    public static bool IsValidAddress(string provider, string address) => provider == AzureOpenAi
        ? AzureAddress().IsMatch(address)
        : ApiUrls.IsValidBaseUrl(address) && !IsAzureHost(ApiUrls.HostOf(address));

    /// <summary>The sign-in in the terms the Worker's HTTP code uses.</summary>
    public static (string Type, string Name, string TokenUrl, string Scope) Auth(string authType, string tenantId, string clientId) => authType switch
    {
        Bearer => (ApiAuthTypes.Bearer, "", "", ""),
        ApiKey => (ApiAuthTypes.ApiKeyHeader, "api-key", "", ""),
        Entra => (ApiAuthTypes.OAuthClientCredentials, clientId, $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token", EntraScope),
        _ => (ApiAuthTypes.None, "", "", ""),
    };

    /// <summary>From Microsoft's v1 examples (ADR 0087, "Not confirmed yet": another page names cognitiveservices.azure.com).</summary>
    public const string EntraScope = "https://ai.azure.com/.default";

    internal static IReadOnlyList<AiModelDto> ReadModels(string json) => JsonSerializer.Deserialize<List<AiModelDto>>(json, JsonSerializerOptions.Web) ?? [];

    internal static string WriteModels(IReadOnlyList<AiModelDto> models) => JsonSerializer.Serialize(models, JsonSerializerOptions.Web);

    internal static IReadOnlyList<Guid> ReadWorkflowIds(string ids) => [.. ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)];
}

/// <summary>Which addresses count as inside the bank (ADR 0087): private ones, and the networks the administrator lists.</summary>
public static class AiNetworks
{
    private static readonly IPNetwork[] Private =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("fc00::/7")];

    public static bool IsInternal(IPAddress address, IReadOnlyList<IPNetwork> listed)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(listed);
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return Private.Any(n => n.Contains(plain)) || listed.Any(n => n.Contains(plain));
    }
}
