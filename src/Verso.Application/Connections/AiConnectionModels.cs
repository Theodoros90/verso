using System.Net;

namespace Verso.Application.Connections;

/// <summary>One approved model. <paramref name="Name"/>: the name the server knows (Azure: the deployment name). <paramref name="Kind"/>: <c>standard</c> or <c>reasoning</c>.
/// <paramref name="LargeForms"/>: Anthropic and Bedrock only, the model takes more than <see cref="AiModelClient.MaxEmptyValues"/> values that may be empty (ADR 0088).
/// <paramref name="Pictures"/>: the model can read pictures (ADR 0090); never for a custom REST endpoint, whose request holds text only.</summary>
public sealed record AiModelDto(string Name, string Label, string Kind, bool LargeForms = false, bool Pictures = false);

public sealed record AiConnectionWorkflowDto(Guid Id, string Key, string Name);

/// <summary>
/// Creates or updates an AI connection (ADR 0087). <see cref="Address"/>: the server's or resource's address, or for the providers of ADR 0088 the location
/// (<c>eu</c>, <c>us</c>, <c>global</c>, or an AWS region). <see cref="TenantId"/> is Google's project id and <see cref="ClientId"/> the AWS access key id there. <see cref="Key"/> and <see cref="Provider"/> are used on create only. <see cref="Secret"/>: null keeps the
/// stored one, a value replaces it; <see cref="ClearSecret"/> removes it. <see cref="RequestTemplate"/> and <see cref="AnswerPath"/>: custom REST endpoints only, whose
/// <see cref="ClientId"/> is the name of the key's header (ADR 0087 addendum 1). Permissions left out get the provider's default on create (self-hosted: everything,
/// cloud: nothing) and keep the saved value on update.
/// </summary>
public sealed record SaveAiConnectionRequest(
    string? Key, string? Name, string? Provider, string? Address, string? AuthType, string? TenantId, string? ClientId, string? Secret, bool? ClearSecret,
    IReadOnlyList<AiModelDto>? Models, string? ProcessingLocation, bool? AllWorkflows, IReadOnlyList<Guid>? WorkflowIds, bool? AllowMappings, bool? AllowAssistant,
    string? RequestTemplate = null, string? AnswerPath = null, bool? AllowPrompts = null, bool? AllowPictures = null, bool? AllowChecks = null, bool? AllowTemplateText = null);

/// <summary>An AI connection as the Configuration screen sees it. No secret: only whether one is stored.</summary>
public sealed record AiConnectionDto(
    Guid Id, string Key, string Name, string Provider, string Address, string AuthType, string TenantId, string ClientId, bool HasSecret,
    IReadOnlyList<AiModelDto> Models, string ProcessingLocation, bool AllWorkflows, IReadOnlyList<AiConnectionWorkflowDto> Workflows, bool AllowMappings,
    bool AllowAssistant, bool IsActive, DateTimeOffset UpdatedAt, string UpdatedBy, string RequestTemplate, string AnswerPath, bool AllowPrompts, bool AllowPictures, bool AllowChecks,
    bool AllowTemplateText);

/// <summary>What the designer needs to pick a connection and a model, and to warn when a workflow may not use it. Never the address or the sign-in.</summary>
public sealed record AiConnectionOptionDto(
    string Key, string Name, string Provider, IReadOnlyList<AiModelDto> Models, bool AllWorkflows, IReadOnlyList<Guid> WorkflowIds, bool AllowsMappings, bool AllowsPrompts, bool AllowsPictures, bool AllowsChecks);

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

/// <summary>Worker settings (ADR 0087): whether bank data may go to a cloud provider at all, which providers the bank approved (ADR 0088), and the bank's internal networks that use public addresses.</summary>
public sealed class AiConnectionOptions
{
    public const string Section = "AiConnections";
    public bool CloudEnabled { get; set; }
    /// <summary>Only Azure OpenAI until an administrator lists others, so switching the cloud on doesn't open every provider.</summary>
    public IReadOnlyList<string> CloudProviders { get; set; } = [AiProviders.AzureOpenAi];
    public IReadOnlyList<IPNetwork> InternalNetworks { get; set; } = [];

    /// <summary>Reads the section. A network or provider that can't be read is an error: ignoring it would silently change where data may go.</summary>
    public static AiConnectionOptions Create(string? cloudEnabled, IEnumerable<string> networks, IEnumerable<string>? providers = null)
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

        var approved = (providers ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (approved.Find(p => !AiProviders.Cloud.Contains(p)) is { } unknown)
        {
            throw new InvalidOperationException($"{Section}:{nameof(CloudProviders)} has '{unknown}'. Use: {string.Join(", ", AiProviders.Cloud)}.");
        }

        var result = new AiConnectionOptions { CloudEnabled = cloud, InternalNetworks = parsed };
        if (approved.Count > 0)
        {
            result.CloudProviders = approved;
        }

        return result;
    }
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
