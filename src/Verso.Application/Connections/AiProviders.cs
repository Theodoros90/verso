using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Verso.Application.Connections;

/// <summary>
/// The providers, their sign-in types and addresses (ADR 0087, ADR 0088). For Azure OpenAI and a self-hosted server the connection's address is typed; for the
/// others it is only the chosen location (Bedrock: the AWS region) and Verso builds the host, so nobody types a cloud address.
/// </summary>
public static partial class AiProviders
{
    public const string SelfHosted = "self-hosted";
    public const string AzureOpenAi = "azure-openai";
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";
    public const string GoogleGemini = "google-gemini";
    public const string AwsBedrock = "aws-bedrock";
    /// <summary>Local and self-hosted (ADR 0087 addendum 1): <see cref="SelfHosted"/> is any OpenAI-compatible server, and Ollama and vLLM are called the same way.</summary>
    public const string Ollama = "ollama";
    public const string Vllm = "vllm";
    /// <summary>A self-hosted endpoint with its own JSON: the administrator writes the request (<see cref="AiRestTemplate"/>).</summary>
    public const string CustomRest = "custom-rest";
    public static readonly IReadOnlyList<string> Local = [Ollama, Vllm, SelfHosted, CustomRest];
    public static readonly IReadOnlyList<string> All = [.. Local, AzureOpenAi, OpenAi, Anthropic, GoogleGemini, AwsBedrock];
    public static readonly IReadOnlyList<string> Cloud = [AzureOpenAi, OpenAi, Anthropic, GoogleGemini, AwsBedrock];

    public const string None = "none";
    public const string Bearer = "bearer";
    public const string ApiKey = "api-key";
    public const string Entra = "entra";
    /// <summary>Google: the service account's e-mail address (client id) and private key (secret).</summary>
    public const string ServiceAccount = "service-account";
    /// <summary>AWS: the access key id (client id) and the secret access key (secret).</summary>
    public const string AccessKey = "access-key";

    public const string Standard = "standard";
    public const string Reasoning = "reasoning";

    /// <summary>The locations of the providers that offer a fixed few. Bedrock takes an AWS region instead.</summary>
    public const string Eu = "eu";
    public const string Us = "us";
    public const string Global = "global";

    public const int MaxModels = 20;
    public const int MaxWorkflows = 50;
    public const int MaxLocationLength = 100;

    /// <summary>From Microsoft's v1 examples (ADR 0087, "Not confirmed yet": another page names cognitiveservices.azure.com).</summary>
    public const string EntraScope = "https://ai.azure.com/.default";
    public const string GoogleTokenUrl = "https://oauth2.googleapis.com/token";
    public const string GoogleScope = "https://www.googleapis.com/auth/cloud-platform";
    public const string AnthropicVersion = "2026-10-21";

    /// <summary>Host endings of the cloud providers. A self-hosted connection or an older API connection may never name one, whatever address it has.</summary>
    private static readonly string[] CloudDomains =
        ["openai.azure.com", "services.ai.azure.com", "cognitiveservices.azure.com", "openai.com", "anthropic.com", "claude.com", "googleapis.com"];

    private static readonly string[] AwsDomains = ["amazonaws.com", "api.aws"];

    public static bool IsCloud(string provider) => !Local.Contains(provider);

    /// <summary>Whether the request keeps the chat-completions form.</summary>
    public static bool UsesChatForm(string? provider) => provider is not (CustomRest or Anthropic or GoogleGemini or AwsBedrock);

    /// <summary>Whether a model takes only a few values that may be empty, unless an administrator says it takes large forms (ADR 0088, section 5).</summary>
    public static bool LimitsEmptyValues(string? provider) => provider is Anthropic or AwsBedrock;

    public static IReadOnlyList<string> AuthTypes(string provider) => provider switch
    {
        AzureOpenAi => [ApiKey, Entra],
        OpenAi or Anthropic => [ApiKey],
        GoogleGemini => [ServiceAccount],
        AwsBedrock => [AccessKey],
        _ => [None, Bearer, ApiKey],
    };

    /// <summary>The location choices; empty when the provider has none (a typed address, or an AWS region).</summary>
    public static IReadOnlyList<string> Locations(string provider) => provider switch
    {
        OpenAi or GoogleGemini => [Eu, Us, Global],
        Anthropic => [Us, Global],
        _ => [],
    };

    /// <summary>Whether a host belongs to a cloud AI provider. Of AWS only the Bedrock names: a bank may run its own server on AWS.</summary>
    public static bool IsCloudHost(string? host)
    {
        if (host is null)
        {
            return false;
        }

        var name = host.TrimEnd('.');
        bool Under(string domain) => name.Equals(domain, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        return CloudDomains.Any(Under) || (AwsDomains.Any(Under) && name.Split('.').Any(l => l.StartsWith("bedrock", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>One resource name and one of the two endings Microsoft documents for the v1 API; nothing else, so the host can't be another service.</summary>
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\.(openai|services\.ai)\.azure\.com\z", RegexOptions.CultureInvariant)]
    public static partial Regex AzureAddress();

    /// <summary>An AWS region of the ordinary or US government partition (China and the European Sovereign Cloud have other host names).</summary>
    [GeneratedRegex(@"^(?!cn-)[a-z]{2}(-[a-z]{2,12}){1,2}-[0-9]{1,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AwsRegion();

    [GeneratedRegex(@"^[a-z][a-z0-9-]{4,28}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleProject();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}@[a-z0-9.-]{1,100}\.gserviceaccount\.com\z", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleEmail();

    /// <summary>A long-term access key id. Temporary ones (ASIA…) need a session token, which Verso doesn't keep.</summary>
    [GeneratedRegex(@"^AKIA[A-Z0-9]{12,124}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyId();

    /// <summary>One path segment: no slash and no "..".</summary>
    [GeneratedRegex(@"^(?!.*\.\.)[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleModel();

    /// <summary>A model or inference profile id such as eu.anthropic.claude-…; never an ARN, which would hide where data is processed.</summary>
    [GeneratedRegex(@"^(?!.*\.\.)[a-z0-9-]{1,30}\.[A-Za-z0-9][A-Za-z0-9.:_-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BedrockModel();

    /// <summary>The header a custom REST endpoint takes its key in. Not one that HTTP itself uses.</summary>
    [GeneratedRegex(@"^(?!(?:host|connection|cookie|expect|te|trailer|upgrade|accept|transfer-encoding|content-.*|proxy-.*)\z)[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex KeyHeader();

    public static bool IsKeyHeader(string value) => KeyHeader().IsMatch(value);

    public static bool IsGoogleProject(string value) => GoogleProject().IsMatch(value);

    public static bool IsGoogleEmail(string value) => GoogleEmail().IsMatch(value);

    public static bool IsAwsAccessKeyId(string value) => AwsAccessKeyId().IsMatch(value);

    public static bool IsAwsRegion(string value) => AwsRegion().IsMatch(value);

    /// <summary>The root the request's path is added to. For the providers without a typed address the host comes from the location only.</summary>
    public static string BaseUrl(string provider, string address) => provider switch
    {
        AzureOpenAi => $"https://{address}/openai/v1",
        OpenAi => address == Global ? "https://api.openai.com/v1" : $"https://{address}.api.openai.com/v1",
        Anthropic => "https://api.anthropic.com/v1",
        GoogleGemini => address == Global ? "https://aiplatform.googleapis.com/v1" : $"https://aiplatform.{address}.rep.googleapis.com/v1",
        AwsBedrock => $"https://bedrock-runtime.{address}.amazonaws.com",
        CustomRest => new Uri(address).GetLeftPart(UriPartial.Authority), // its path is the request's path
        _ => address,
    };

    public static bool IsValidAddress(string provider, string address) => provider switch
    {
        AzureOpenAi => AzureAddress().IsMatch(address),
        _ when !IsCloud(provider) => ApiUrls.IsValidBaseUrl(address) && !IsCloudHost(ApiUrls.HostOf(address)),
        AwsBedrock => AwsRegion().IsMatch(address),
        _ => Locations(provider).Contains(address),
    };

    /// <summary>What is wrong with a model's name for this provider and location, or null. The general name rule is checked separately.</summary>
    public static string? ModelProblem(string provider, string address, string model)
    {
        if (provider == GoogleGemini && !GoogleModel().IsMatch(model))
        {
            return $"'{model}' is not a Gemini model id, such as gemini-2.5-flash.";
        }

        if (provider != AwsBedrock)
        {
            return null;
        }

        if (!BedrockModel().IsMatch(model))
        {
            return $"'{model}' is not a Bedrock model id, such as eu.anthropic.claude-sonnet-5-6 (an ARN can't be used: it doesn't say where data is processed).";
        }

        return address.StartsWith("eu-", StringComparison.Ordinal) && BedrockArea(model) is { } area && area is not (Eu or Global)
            ? $"'{model}' is processed outside Europe ({area}), but the region is {address}. Use an id that starts with eu., one without an area, or another connection."
            : null;
    }

    /// <summary>The area at the start of a Bedrock id (<c>eu.</c>, <c>us.</c>, <c>apac.</c>, <c>global.</c> …), or null for a model of the region itself.</summary>
    private static string? BedrockArea(string model)
    {
        var first = model.Split('.')[0];
        return first.Length == 2 || first is Global or "apac" or "us-gov" ? first : null; // no model maker has a two-letter name
    }

    /// <summary>Where one model's requests are processed, from the administrator's choices; for the audit and the screens. Azure: the typed note.</summary>
    public static string ProcessingLocation(string provider, string address, string model, string typed) => provider switch
    {
        _ when !IsCloud(provider) => "",
        AzureOpenAi => typed,
        AwsBedrock => BedrockArea(model) switch { null => address, Global => "Worldwide", Eu => "EU", var area => $"AWS area {area}" },
        _ => address switch { Eu => provider == OpenAi ? "Europe" : "EU", Us => "United States", _ => "Worldwide" },
    };

    /// <summary>The locations of all approved models together.</summary>
    internal static string ProcessingLocations(string provider, string address, IReadOnlyList<AiModelDto> models, string typed)
    {
        var all = string.Join(", ", models.Select(m => ProcessingLocation(provider, address, m.Name, typed)).Distinct(StringComparer.Ordinal));
        return all.Length > MaxLocationLength ? all[..MaxLocationLength] : all;
    }

    /// <summary>The connection's sign-in in the terms the Worker's HTTP code uses.</summary>
    public static ApiConnectionSettings Settings(string provider, string address, string authType, string tenantId, string clientId, string secret, TimeSpan timeout)
    {
        var (type, name, tokenUrl, scope) = authType switch
        {
            Bearer => (ApiAuthTypes.Bearer, "", "", ""),
            ApiKey when provider == OpenAi => (ApiAuthTypes.Bearer, "", "", ""),
            ApiKey => (ApiAuthTypes.ApiKeyHeader, provider switch { Anthropic => "x-api-key", CustomRest => clientId, _ => "api-key" }, "", ""),
            Entra => (ApiAuthTypes.OAuthClientCredentials, clientId, $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token", EntraScope),
            ServiceAccount => (ApiAuthTypes.GoogleServiceAccount, clientId, GoogleTokenUrl, GoogleScope),
            AccessKey => (ApiAuthTypes.AwsSignature, clientId, "", address),
            _ => (ApiAuthTypes.None, "", "", ""),
        };
        return new ApiConnectionSettings(BaseUrl(provider, address), "", type, name, secret, tokenUrl, scope, timeout)
        {
            Headers = provider == Anthropic ? [new("anthropic-version", AnthropicVersion)] : [],
        };
    }

    // "largeForms": false is left out, so a list saved before ADR 0088 stays equal to the same list saved again.
    private static readonly JsonSerializerOptions Stored = new(JsonSerializerOptions.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    internal static IReadOnlyList<AiModelDto> ReadModels(string json) => JsonSerializer.Deserialize<List<AiModelDto>>(json, JsonSerializerOptions.Web) ?? [];

    internal static string WriteModels(IReadOnlyList<AiModelDto> models) => JsonSerializer.Serialize(models, Stored);

    internal static IReadOnlyList<Guid> ReadWorkflowIds(string ids) => [.. ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)];
}
