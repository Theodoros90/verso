using Microsoft.EntityFrameworkCore;
using Verso.Domain.Ingestion;

namespace Verso.Application.Forms;

/// <summary>
/// The Worker's hourly pass over customer form links (ADR 0071): an open link past its time becomes Expired and its carried values are emptied. One
/// conditional statement that re-checks <c>Status = 'Open'</c>, so a link a customer is using at that moment is never touched. Rows are kept as the trace.
/// </summary>
public sealed class FormRequestRetention(IVersoDbContext db, TimeProvider clock)
{
    public Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.FormRequests.Where(r => r.Status == FormRequestStatus.Open && r.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, FormRequestStatus.Expired).SetProperty(r => r.Carried, "{}"), ct);
    }
}
