namespace Verso.Worker;

/// <summary>The startup warning when Extract fields uses a model server on this machine (Development only, ADR 0027 addendum 1).</summary>
internal static partial class AiExtractDevModelLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Development: Extract fields steps use the local model server {DevModelUrl} instead of their API connection (AiExtract:DevModelUrl).")]
    public static partial void UsingLocalModel(ILogger logger, string devModelUrl);
}
