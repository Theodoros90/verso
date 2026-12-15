using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>Records metadata files instead of writing them (Write metadata file step, local location, ADR 0046).</summary>
internal sealed class FakeMetadataFolderWriter : IMetadataFolderWriter
{
    private readonly List<MetadataFileWrite> _writes = [];
    private int _failed;

    /// <summary>Thrown instead of a success while <see cref="FailTimes"/> calls have not failed yet.</summary>
    public MetadataFileException? Failure { get; set; }

    public int FailTimes { get; set; } = int.MaxValue;

    /// <summary>Called during each call (after it was recorded) with the 1-based call number and the token.</summary>
    public Action<int, CancellationToken>? During { get; set; }

    public bool Replaced { get; set; }

    public IReadOnlyList<MetadataFileWrite> Writes
    {
        get
        {
            lock (_writes)
            {
                return [.. _writes];
            }
        }
    }

    public Task<bool> WriteAsync(MetadataFileWrite write, CancellationToken ct)
    {
        int call;
        lock (_writes)
        {
            _writes.Add(write);
            call = _writes.Count;
        }

        During?.Invoke(call, ct);
        ct.ThrowIfCancellationRequested();
        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            throw Failure;
        }

        return Task.FromResult(Replaced);
    }
}
