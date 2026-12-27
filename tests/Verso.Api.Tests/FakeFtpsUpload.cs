using Verso.Application.Ftps;
using Verso.Application.Sftp;

namespace Verso.Api.Tests;

/// <summary>Stands in for the FTPS server behind an Upload to FTPS step (as <see cref="FakeSftpUpload"/>): answers as told, records every request. Never connects.</summary>
internal sealed class FakeFtpsUpload : IFtpsUpload
{
    private int _failed;

    /// <summary>Returned instead of a success while <see cref="FailTimes"/> calls have not failed yet.</summary>
    public FtpsUploadResult? Failure { get; set; }

    public int FailTimes { get; set; } = int.MaxValue;

    /// <summary>When set, every call throws it.</summary>
    public Exception? Throw { get; set; }

    /// <summary>Called during each call, after it was recorded; may cancel the Worker's shutdown token.</summary>
    public Action? During { get; set; }

    public bool Replaced { get; set; }

    public List<(string Connection, SftpUploadPlan Plan)> Requests { get; } = [];

    public int CallCount => Requests.Count;

    public Task<FtpsUploadResult> RunAsync(string connectionKey, SftpUploadPlan plan, CancellationToken ct)
    {
        Requests.Add((connectionKey, plan));
        During?.Invoke();
        ct.ThrowIfCancellationRequested();
        if (Throw is not null)
        {
            throw Throw;
        }

        return Task.FromResult(Failure is not null && _failed++ < FailTimes ? Failure : FtpsUploadResult.Success(Replaced, 12));
    }
}
