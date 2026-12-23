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

        // A write with an expected SHA-256 replaces the file it read: it becomes what ReadAsync returns from now on.
        lock (_files)
        {
            _files[(write.Location, write.SubFolder, write.FileName)] = write.Content;
        }

        return Task.FromResult(Replaced);
    }

    private readonly Dictionary<(string Location, string SubFolder, string FileName), byte[]> _files = [];

    /// <summary>Puts a file where <see cref="ReadAsync"/> finds it (Add rows to Excel).</summary>
    public void Seed(string location, string subFolder, string fileName, byte[] content)
    {
        lock (_files)
        {
            _files[(location, subFolder, fileName)] = content;
        }
    }

    /// <summary>The file as it is now: seeded, or the last one written under that name. Null when there is none.</summary>
    public byte[]? Current(string location, string subFolder, string fileName)
    {
        lock (_files)
        {
            return _files.TryGetValue((location, subFolder, fileName), out var content) ? content : null;
        }
    }

    /// <summary>Thrown by <see cref="ReadAsync"/> instead of returning the file.</summary>
    public MetadataFileException? ReadFailure { get; set; }

    public Task<byte[]?> ReadAsync(string location, string subFolder, string fileName, long maxBytes, CancellationToken ct)
    {
        if (ReadFailure is not null)
        {
            throw ReadFailure;
        }

        return Task.FromResult(Current(location, subFolder, fileName));
    }
}
