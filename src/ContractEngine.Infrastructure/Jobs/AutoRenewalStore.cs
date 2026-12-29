using ContractEngine.Core.Enums;
using ContractEngine.Core.Interfaces;
using ContractEngine.Core.Models;
using ContractEngine.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace ContractEngine.Infrastructure.Jobs;

/// <summary>
/// EF Core implementation of <see cref="IAutoRenewalStore"/>. Uses
/// <c>IgnoreQueryFilters()</c> for cross-tenant access since the auto-renewal job runs
/// without a resolved tenant context.
/// </summary>
public sealed class AutoRenewalStore : IAutoRenewalStore
{
    public const int MaxBatchSize = 500;

    private readonly ContractDbContext _db;

    public AutoRenewalStore(ContractDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<Contract>> LoadAutoRenewalCandidatesAsync(
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        return await _db.Contracts
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(c =>
                c.Status == ContractStatus.Expiring &&
                c.AutoRenewal &&
                c.EndDate != null &&
                c.EndDate <= today)
            .OrderBy(c => c.EndDate)
            .ThenBy(c => c.Id)
            .Take(MaxBatchSize)
            .ToListAsync(cancellationToken);
    }

    public async Task SaveRenewalAsync(
        Contract contract,
        ContractVersion version,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _db.Contracts.Update(contract);
            _db.ContractVersions.Add(version);
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // Keep the cross-tenant batch DbContext clean so one failure cannot poison later saves.
            _db.ChangeTracker.Clear();
        }
    }
}
