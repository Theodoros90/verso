using Verso.Application.Signatures;

namespace Verso.Api.Tests;

/// <summary>
/// Stands in for DocuSign behind a Request e-signature step: answers with the result it is given (an envelope id by default), or throws; records every
/// envelope so tests can count how often one would have been sent. Never connects.
/// </summary>
internal sealed class FakeSignatureSend : ISignatureSend
{
    public const string EnvelopeId = "4f1c2a9e-0b7d-4e55-9a31-2c6f0e8d1b42";

    private readonly List<(string Connection, EnvelopeDraft Draft)> _calls = [];

    /// <summary>Returned instead of a success when set.</summary>
    public SignatureSendResult? Result { get; set; }

    /// <summary>When set, every call throws it.</summary>
    public Exception? Throw { get; set; }

    /// <summary>Called during each call (after it was recorded) with the 1-based call number and the token; may cancel the Worker's shutdown token.</summary>
    public Action<int, CancellationToken>? During { get; set; }

    public IReadOnlyList<(string Connection, EnvelopeDraft Draft)> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public int CallCount => Calls.Count;

    public Task<SignatureSendResult> RunAsync(string connectionKey, EnvelopeDraft draft, CancellationToken ct)
    {
        int call;
        lock (_calls)
        {
            _calls.Add((connectionKey, draft));
            call = _calls.Count;
        }

        During?.Invoke(call, ct);
        ct.ThrowIfCancellationRequested();
        if (Throw is not null)
        {
            throw Throw;
        }

        return Task.FromResult(Result ?? SignatureSendResult.Success(EnvelopeId, 201, 9));
    }
}
