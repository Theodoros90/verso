using System.Text;
using Verso.Application.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// Stands in for the SOAP service behind a Call SOAP service step: answers with an envelope around <see cref="Body"/>, or the results queued in
/// <see cref="Next"/> (mapped for the step's effect as the real service does); records every request. Never connects.
/// </summary>
internal sealed class FakeSoapCall : ISoapCall
{
    private readonly List<SoapCallRequest> _requests = [];

    /// <summary>What the Body of every success holds.</summary>
    public string Body { get; set; } = "<Ok xmlns=\"urn:t\"/>";

    public Queue<SoapCallResult> Next { get; } = new();

    /// <summary>Called during each call, after it was recorded.</summary>
    public Action? During { get; set; }

    public IReadOnlyList<SoapCallRequest> Requests => _requests;

    public static SoapEnvelope Envelope(string body) =>
        SoapEnvelope.Read(SoapEnvelope.Write(SoapEnvelope.Version11, [], Encoding.UTF8.GetBytes(body)))!;

    public static SoapCallResult Fault(string code, string reason = "secret reason") =>
        SoapCallResult.Faulted(500, Envelope($"<soap:Fault><faultcode>soap:{code}</faultcode><faultstring>{reason}</faultstring><detail><no>E17</no></detail></soap:Fault>").Fault!, 10, 20, 3);

    public Task<SoapCallResult> RunAsync(SoapCallRequest request, CancellationToken ct)
    {
        _requests.Add(request);
        During?.Invoke();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Next.TryDequeue(out var next)
            ? SoapCallService.ForEffect(next, request.Changes)
            : SoapCallResult.Success(200, Envelope(Body), request.Envelope.Length, 100, 5));
    }
}
