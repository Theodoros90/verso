using Verso.Application.Sftp;

namespace Verso.Api.Tests;

/// <summary>
/// Stands in for the SFTP server behind an Upload to SFTP step: answers with the result it is given (a success by default, or a failure a set number of
/// times), or throws; records every request (connection and plan) so tests can count how often a file would have been put in place. Never connects.
/// </summary>
internal sealed class FakeSftpUpload : ISftpUpload
{
    private readonly List<(string Connection, SftpUploadPlan Plan)> _requests = [];
    private int _failed;

    /// <summary>Returned instead of a success while <see cref="FailTimes"/> calls have not failed yet.</summary>
    public SftpUploadResult? Failure { get; set; }

    public int FailTimes { get; set; } = int.MaxValue;

    /// <summary>When set, every call throws it.</summary>
    public Exception? Throw { get; set; }

    /// <summary>Called during each call (after it was recorded) with the 1-based call number and the token; may cancel the Worker's shutdown token.</summary>
    public Action<int, CancellationToken>? During { get; set; }

    public bool Replaced { get; set; }

    public IReadOnlyList<(string Connection, SftpUploadPlan Plan)> Requests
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

    public Task<SftpUploadResult> RunAsync(string connectionKey, SftpUploadPlan plan, CancellationToken ct)
    {
        int call;
        lock (_requests)
        {
            _requests.Add((connectionKey, plan));
            call = _requests.Count;
        }

        During?.Invoke(call, ct);
        ct.ThrowIfCancellationRequested();
        if (Throw is not null)
        {
            throw Throw;
        }

        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            return Task.FromResult(Failure);
        }

        return Task.FromResult(SftpUploadResult.Success(Replaced, 12));
    }
}
