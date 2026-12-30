using System.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Escalated.Data;

/// <summary>Saves several steps together, also for a caller that has a transaction open on the context.</summary>
internal static class OwnOrOuterTransaction
{
    private const string Savepoint = "escalated_save";

    /// <summary>
    /// Whether <see cref="SaveTogetherAsync"/> leaves nothing behind when it fails, so it may be called
    /// again. False inside a caller's transaction without savepoints: there only the caller can undo it.
    /// </summary>
    public static bool FailedSaveIsUndone(this EscalatedDbContext db) =>
        db.Database.CurrentTransaction is { } outer
            ? outer.SupportsSavepoints
            : db.Database.GetEnlistedTransaction() is null && Transaction.Current is null;

    /// <summary>
    /// Runs the steps in a transaction, through the execution strategy, so hosts that retry transient
    /// failures can use it; <paramref name="verify"/> tells whether a commit without an answer went
    /// through. Inside a caller's transaction they run once, as a part of it. What a failed attempt
    /// loaded or added is no longer tracked afterwards; what was tracked before stays.
    /// </summary>
    public static async Task SaveTogetherAsync(this EscalatedDbContext db, Func<CancellationToken, Task> steps,
        Func<CancellationToken, Task<bool>> verify, CancellationToken ct)
    {
        var known = db.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        void Forget()
        {
            foreach (var entry in db.ChangeTracker.Entries().Where(e => !known.Contains(e.Entity)).ToList())
                entry.State = EntityState.Detached;
        }

        try
        {
            if (db.Database.CurrentTransaction is { SupportsSavepoints: true } outer)
            {
                await outer.CreateSavepointAsync(Savepoint, ct);
                try
                {
                    await steps(ct);
                }
                catch
                {
                    // The caller may commit its transaction although this failed.
                    await outer.RollbackToSavepointAsync(Savepoint, CancellationToken.None);
                    throw;
                }
            }
            else if (!db.FailedSaveIsUndone())
            {
                await steps(ct);
            }
            else
            {
                await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(token =>
                {
                    Forget();
                    return steps(token);
                }, verify, ct);
            }
        }
        catch
        {
            Forget();
            throw;
        }
    }
}
