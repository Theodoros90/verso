using System.Text.Json;
using Verso.Application.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// Stands in for the partner API behind a Deliver via API step: answers with the result it is given (a 201 without an answer by default, or
/// <see cref="Answer"/> as the JSON answer), or throws; records every request so tests can count how often something would have been posted. Never connects.
/// </summary>
internal sealed class FakeApiDelivery : IApiDelivery
{
    private readonly List<ApiDeliveryRequest> _requests = [];

    /// <summary>Returned instead of a success when set.</summary>
    public ApiDeliveryResult? Result { get; set; }

    /// <summary>The JSON answer of a success, or null for none.</summary>
    public string? Answer { get; set; }

    /// <summary>When set, every call throws it.</summary>
    public Exception? Throw { get; set; }

    /// <summary>Called during each call (after it was recorded) with the 1-based call number and the token; may cancel the Worker's shutdown token.</summary>
    public Action<int, CancellationToken>? During { get; set; }

    public IReadOnlyList<ApiDeliveryRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public int CallCount => Requests.Count;

    public Task<ApiDeliveryResult> RunAsync(ApiDeliveryRequest request, CancellationToken ct)
    {
        int call;
        lock (_requests)
        {
            _requests.Add(request);
            call = _requests.Count;
        }

        During?.Invoke(call, ct);
        ct.ThrowIfCancellationRequested();
        if (Throw is not null)
        {
            throw Throw;
        }

        if (Result is not null)
        {
            return Task.FromResult(Result);
        }

        JsonElement? body = Answer is null ? null : JsonSerializer.Deserialize<JsonElement>(Answer);
        return Task.FromResult(ApiDeliveryResult.Success(201, body, request.Body.Length, Answer?.Length ?? 0, 7));
    }
}
