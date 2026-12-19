using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace OpenLethe.Data;

public sealed class AccountStore(AppDbContext ctx)
{
    /// Persist mutations made to a tracked account (admin panel, dashboard reset).
    public Task<int> SaveAsync(CancellationToken ct = default) => ctx.SaveChangesAsync(ct);

    public Task<Account?> FindByUsernameAsync(string username, CancellationToken ct = default) =>
        ctx.Accounts.SingleOrDefaultAsync(a => a.Username == username, ct);

    /// Just the IngameId, for callers that only need to know the account exists and who
    /// it is. Loading the entity instead would read a dozen JSON documents nobody asked for.
    public Task<int?> FindIngameIdAsync(string username, CancellationToken ct = default) =>
        ctx.Accounts.Where(a => a.Username == username)
            .Select(a => (int?)a.IngameId).SingleOrDefaultAsync(ct);

    /// The single account this server serves. A local install has exactly one: the fixed
    /// local user (see LocalUser), created at startup. Used as the fallback for any request
    /// whose identity we do not track - every client token we did not mint ourselves.
    public Task<Account?> GetLocalAsync(CancellationToken ct = default) =>
        ctx.Accounts.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).FirstOrDefaultAsync(ct);

    /// Returns the local account, creating it under `username` on first run. An account renamed
    /// by the save editor keeps its row: only a database with no account at all gets a new one,
    /// so the name is presentation, not identity.
    public async Task<Account?> GetOrCreateLocalAsync(string username, CancellationToken ct = default) =>
        await GetLocalAsync(ct) ?? await GetOrCreateByUsernameAsync(username, ct) ?? await GetLocalAsync(ct);

    /// Get-or-create by name, for tests and for the first-run account.
    public async Task<Account?> GetOrCreateByUsernameAsync(string username, CancellationToken ct = default)
    {
        var existing = await FindByUsernameAsync(username, ct);
        if (existing is not null) return existing;

        var created = await CreateAsync(username, ct);
        if (created is not null) return created;

        // Lost the insert race (or the name is taken by a concurrent writer): read theirs.
        return await FindByUsernameAsync(username, ct);
    }

    /// Null when 32 attempts all lost to concurrent writers - a caller re-fetches and
    /// gets the winner's row. SQLite has no identity columns outside the primary key, so
    /// IngameId is app-assigned: read max+1, insert, retry on a unique violation. The
    /// server is single-user, so this only ever races itself (startup + a first request).
    private async Task<Account?> CreateAsync(string username, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var nextId = (await ctx.Accounts.MaxAsync(a => (int?)a.IngameId, ct) ?? 0) + 1;
            var now = DateTime.UtcNow;
            var account = new Account
            {
                Id = Guid.NewGuid(),
                Username = username,
                IngameId = nextId,
                CreatedAt = now,
                UpdatedAt = now,
            };
            ctx.Accounts.Add(account);
            try
            {
                await ctx.SaveChangesAsync(ct);
                return account;
            }
            catch (DbUpdateException e) when (IsRetryable(e))
            {
                // Detach the failed insert so this context stays usable for the retry.
                ctx.Entry(account).State = EntityState.Detached;

                // The name itself is taken: that is the winner's row, not a new account.
                if (await FindByUsernameAsync(username, ct) is not null) return null;

                // SQLite serializes writers; back off so the retry does not collide again.
                await Task.Delay(5 + attempt * 5, ct);
            }
        }
        return null;
    }

    // SQLITE_CONSTRAINT (19: a unique index rejected the row) or SQLITE_BUSY (5: another
    // connection held the write lock past the busy timeout).
    private static bool IsRetryable(DbUpdateException e) =>
        e.InnerException is SqliteException { SqliteErrorCode: 19 or 5 };
}
