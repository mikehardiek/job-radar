using System.Data;
using System.Text.Json;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace JobRadar.Data.Maintenance;

/// <summary>Counts are rows whose stored normalized names differ from the current <see cref="Normalize"/> output.</summary>
public sealed record RenormalizeResult(
    int DecisionsChanged, int ApplicationsChanged, IReadOnlyList<string> Errors, bool Written, int JobsChanged = 0,
    int JobActionsChanged = 0, int PostingCopiesChanged = 0);

/// <summary>
/// Recomputes CompanyNorm and TitleNorm in Decisions, Applications, Jobs, JobActions and PostingCopies from the raw Company
/// and Title columns. A JobActions row (a mark) keeps the key stored at mark time and is never re-based on its job's names
/// now: it is recomputed from its own posting copy's names when it has one, else by normalizing its stored norms again.
/// Jobs are read as a projection in batches of <see cref="JobBatchSize"/> (no tracking, no descriptions), and the
/// changed norms are staged in a temp table and applied with one set-based UPDATE.
/// Run it after upgrading to a build that changes <see cref="Normalize"/>. All-or-nothing, in one serializable
/// transaction: it refuses, writing nothing, when a new CompanyNorm would be empty, a req decision's TitleNorm
/// would be empty, or two decisions would share the unique key (Scope, CompanyNorm, TitleNorm, Kind).
/// </summary>
public static class Renormalizer
{
    // Approximates the database's collation, so a collision the unique index would reject is reported here
    // with row ids rather than as a failed save. Shared with DecisionImporter.
    private static readonly StringComparer CollationLike = CollationLikeComparer.Instance;

    private sealed record DecisionKey(DecisionScope Scope, string CompanyNorm, string? TitleNorm, DecisionKind Kind);

    private sealed class DecisionKeyComparer : IEqualityComparer<DecisionKey>
    {
        public bool Equals(DecisionKey? x, DecisionKey? y)
            => x is not null && y is not null
               && x.Scope == y.Scope && x.Kind == y.Kind
               && CollationLike.Equals(x.CompanyNorm, y.CompanyNorm)
               // The unique index has no filter, so SQL Server treats two NULL titles as equal.
               && (x.TitleNorm is null ? y.TitleNorm is null : y.TitleNorm is not null && CollationLike.Equals(x.TitleNorm, y.TitleNorm));

        public int GetHashCode(DecisionKey k)
            => HashCode.Combine(k.Scope, k.Kind, CollationLike.GetHashCode(k.CompanyNorm), k.TitleNorm is null ? 0 : CollationLike.GetHashCode(k.TitleNorm));
    }

    /// <summary>Jobs rows read per projection query.</summary>
    public const int JobBatchSize = 10_000;

    private const int CommandTimeoutSeconds = 600;

    public static async Task<RenormalizeResult> RunAsync(JobRadarDbContext db, bool dryRun, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(CommandTimeoutSeconds);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var errors = new List<string>();
        var decisions = await db.Decisions.OrderBy(d => d.Id).ToListAsync(ct);
        // Removed applications too: restore brings them back with the norms they have.
        var applications = await db.Applications.IgnoreQueryFilters().OrderBy(a => a.Id).ToListAsync(ct);

        var decisionsChanged = 0;
        var keys = new List<(long Id, DecisionKey Key)>();
        foreach (var d in decisions)
        {
            var (company, title) = DecisionNorms(d.Company, d.Title);
            if (company.Length == 0)
            {
                errors.Add($"Decisions row {d.Id}: company '{d.Company}' would normalize to empty.");
            }

            if (d.Scope == DecisionScope.Req && title is null)
            {
                errors.Add($"Decisions row {d.Id}: req title would normalize to empty.");
            }

            keys.Add((d.Id, new DecisionKey(d.Scope, company, title, d.Kind)));
            if (!string.Equals(d.CompanyNorm, company, StringComparison.Ordinal)
                || !string.Equals(d.TitleNorm, title, StringComparison.Ordinal))
            {
                decisionsChanged++;
                d.CompanyNorm = company;
                d.TitleNorm = title;
            }
        }

        foreach (var group in keys.GroupBy(k => k.Key, new DecisionKeyComparer()).Where(g => g.Count() > 1))
        {
            var k = group.Key;
            errors.Add(
                $"Decisions rows {string.Join(", ", group.Select(g => g.Id))} would collide on " +
                $"(Scope {k.Scope}, CompanyNorm '{k.CompanyNorm}', TitleNorm {(k.TitleNorm is null ? "NULL" : $"'{k.TitleNorm}'")}, Kind {k.Kind}).");
        }

        var applicationsChanged = 0;
        foreach (var a in applications)
        {
            var (company, title) = ApplicationNorms(a.Company, a.Title);
            if (company.Length == 0)
            {
                errors.Add($"Applications row {a.Id}: company '{a.Company}' would normalize to empty.");
            }

            if (title.Length == 0)
            {
                errors.Add($"Applications row {a.Id}: title would normalize to empty.");
            }

            if (!string.Equals(a.CompanyNorm, company, StringComparison.Ordinal)
                || !string.Equals(a.TitleNorm, title, StringComparison.Ordinal))
            {
                applicationsChanged++;
                a.CompanyNorm = company;
                a.TitleNorm = title;
            }
        }

        var jobsChanged = await StageJobNormsAsync(db, ct);

        // The mark's copy key, from the mark's own snapshot: the names of its posting copy (captured at mark time) when it has
        // one, else its stored norms normalized again. Tracked (the rows are small), so the save below writes them.
        var actions = await (
            from a in db.JobActions
            join c in db.PostingCopies on a.PostingCopyId equals c.Id into cs
            from c in cs.DefaultIfEmpty()
            orderby a.JobId
            select new { Action = a, Company = c == null ? null : c.Company, Title = c == null ? null : c.Title }).ToListAsync(ct);
        var actionsChanged = 0;
        foreach (var x in actions)
        {
            var (company, title) = x.Company is not null && x.Title is not null
                ? JobNorms(x.Company, x.Title)
                : JobNorms(x.Action.CompanyNorm, x.Action.TitleNorm);
            if (!string.Equals(x.Action.CompanyNorm, company, StringComparison.Ordinal)
                || !string.Equals(x.Action.TitleNorm, title, StringComparison.Ordinal))
            {
                actionsChanged++;
                x.Action.CompanyNorm = company;
                x.Action.TitleNorm = title;
            }
        }

        // Posting copies hold large descriptions, so only their names are read and changed rows are updated by id.
        var copies = await db.PostingCopies.AsNoTracking().OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.Company, c.CompanyNorm, c.Title, c.TitleNorm }).ToListAsync(ct);
        var copyUpdates = new List<(long Id, string Company, string Title)>();
        foreach (var c in copies)
        {
            var (company, title) = JobNorms(c.Company, c.Title);
            if (!string.Equals(c.CompanyNorm, company, StringComparison.Ordinal)
                || !string.Equals(c.TitleNorm, title, StringComparison.Ordinal))
            {
                copyUpdates.Add((c.Id, company, title));
            }
        }

        var copiesChanged = copyUpdates.Count;
        RenormalizeResult Result(IReadOnlyList<string> errs, bool written)
            => new(decisionsChanged, applicationsChanged, errs, written, jobsChanged, actionsChanged, copiesChanged);

        if (errors.Count > 0 || decisionsChanged + applicationsChanged + jobsChanged + actionsChanged + copiesChanged == 0)
        {
            await tx.RollbackAsync(ct);
            return Result(errors, written: false);
        }

        // The dry run performs the same save and then rolls back, so a collision only the unique index
        // detects is reported by the dry run exactly as by the real run.
        try
        {
            // Two passes, so a row taking a value another changed row is giving up cannot trip the
            // unique index part-way through: first move changed decisions to unique placeholders.
            var moved = db.ChangeTracker.Entries<DecisionRow>().Where(e => e.State == EntityState.Modified).ToList();
            if (moved.Count > 1)
            {
                var final = moved.Select(e => (e.Entity, e.Entity.CompanyNorm)).ToList();
                foreach (var e in moved)
                {
                    e.Entity.CompanyNorm = $"\u0001renormalize {e.Entity.Id}";
                }

                await db.SaveChangesAsync(ct);
                foreach (var (row, company) in final)
                {
                    row.CompanyNorm = company;
                }
            }

            await db.SaveChangesAsync(ct);
            if (jobsChanged > 0)
            {
                await db.Database.ExecuteSqlRawAsync(
                    $"UPDATE j SET j.[CompanyNorm] = s.[CompanyNorm], j.[TitleNorm] = s.[TitleNorm] FROM [Jobs] j JOIN {JobStage} s ON s.[Id] = j.[Id];",
                    ct);
            }

            foreach (var (id, company, title) in copyUpdates)
            {
                await db.PostingCopies.Where(c => c.Id == id)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.CompanyNorm, company).SetProperty(c => c.TitleNorm, title), ct);
            }
        }
        catch (DbUpdateException ex) when (ex.GetBaseException() is SqlException { Number: 2601 or 2627 } sql)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var indexErrors = new List<string> { $"The new normalized names violate a unique index ({sql.Message})" };
            indexErrors.AddRange(await CollisionsUnderDatabaseCollationAsync(db, keys, ct));
            return Result(indexErrors, written: false);
        }

        if (dryRun)
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return Result([], written: false);
        }

        await tx.CommitAsync(ct);
        return Result([], written: true);
    }

    // Session-scoped; it lives on the transaction's connection and is dropped when that connection closes.
    private const string JobStage = "#renormalize_jobs";

    private sealed record JobNames(long Id, string Company, string CompanyNorm, string Title, string TitleNorm);

    /// <summary>
    /// Reads Jobs as an (Id, names) projection in Id order, JobBatchSize rows at a time, and bulk-copies the rows
    /// whose norms changed into <see cref="JobStage"/>. Must run inside the open transaction. Returns the count.
    /// </summary>
    private static async Task<int> StageJobNormsAsync(JobRadarDbContext db, CancellationToken ct)
    {
        // The UPDATE's assignment does not compare, but declare the target collations anyway.
        await db.Database.ExecuteSqlRawAsync(
            $"""
            DROP TABLE IF EXISTS {JobStage};
            CREATE TABLE {JobStage} ([Id] bigint NOT NULL PRIMARY KEY,
                [CompanyNorm] nvarchar(500) COLLATE DATABASE_DEFAULT NOT NULL,
                [TitleNorm] nvarchar(1000) COLLATE DATABASE_DEFAULT NOT NULL);
            """,
            ct);

        var connection = (SqlConnection)db.Database.GetDbConnection();
        var transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        var changed = 0;
        var table = new DataTable();
        table.Columns.Add("Id", typeof(long));
        table.Columns.Add("CompanyNorm", typeof(string));
        table.Columns.Add("TitleNorm", typeof(string));

        await foreach (var batch in JobBatchesAsync(db, ct))
        {
            table.Clear();
            foreach (var job in batch)
            {
                var (company, title) = JobNorms(job.Company, job.Title);
                if (!string.Equals(job.CompanyNorm, company, StringComparison.Ordinal)
                    || !string.Equals(job.TitleNorm, title, StringComparison.Ordinal))
                {
                    table.Rows.Add(job.Id, company, title);
                }
            }

            if (table.Rows.Count == 0)
            {
                continue;
            }

            using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
            {
                DestinationTableName = JobStage,
                BulkCopyTimeout = 0,
            };
            await bulk.WriteToServerAsync(table, ct);
            changed += table.Rows.Count;
        }

        return changed;
    }

    /// <summary>Keyset-paged, untracked projection of the Jobs name columns; never loads descriptions.</summary>
    private static async IAsyncEnumerable<List<JobNames>> JobBatchesAsync(
        JobRadarDbContext db, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var after = long.MinValue;
        while (true)
        {
            var batch = await db.Jobs.AsNoTracking()
                .Where(j => j.Id > after)
                .OrderBy(j => j.Id)
                .Take(JobBatchSize)
                .Select(j => new JobNames(j.Id, j.Company, j.CompanyNorm, j.Title, j.TitleNorm))
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                yield break;
            }

            yield return batch;
            after = batch[^1].Id;
        }
    }

    private static (string Company, string Title) JobNorms(string company, string title)
        => (Normalize.Company(company), Normalize.Title(title));

    /// <summary>What <see cref="RunAsync"/> stores for a decision: the company norm, and the title norm or null.</summary>
    private static (string Company, string? Title) DecisionNorms(string company, string? title)
    {
        var titleNorm = string.IsNullOrEmpty(title) ? null : Normalize.Title(title);
        return (Normalize.Company(company), titleNorm is "" ? null : titleNorm);
    }

    private static (string Company, string Title) ApplicationNorms(string company, string title)
        => (Normalize.Company(company), Normalize.Title(title));

    /// <summary>
    /// Counts rows whose stored CompanyNorm/TitleNorm differ (ordinally) from what the current
    /// <see cref="Normalize"/> computes, that is, the rows <c>db renormalize</c> would change.
    /// Reads only. With <paramref name="includeJobs"/> false, Jobs is not scanned
    /// and its count is 0 (the import guards need only Decisions).
    /// </summary>
    public static async Task<(int Decisions, int Applications, int Jobs)> CountStaleAsync(
        JobRadarDbContext db, CancellationToken ct, bool includeJobs = true)
    {
        db.Database.SetCommandTimeout(CommandTimeoutSeconds);
        var decisions = await db.Decisions.AsNoTracking()
            .Select(d => new { d.Company, d.CompanyNorm, d.Title, d.TitleNorm }).ToListAsync(ct);
        var applications = await db.Applications.IgnoreQueryFilters().AsNoTracking()
            .Select(a => new { a.Company, a.CompanyNorm, a.Title, a.TitleNorm }).ToListAsync(ct);

        var staleDecisions = decisions.Count(d =>
        {
            var (company, title) = DecisionNorms(d.Company, d.Title);
            return !string.Equals(d.CompanyNorm, company, StringComparison.Ordinal)
                || !string.Equals(d.TitleNorm, title, StringComparison.Ordinal);
        });
        var staleApplications = applications.Count(a =>
        {
            var (company, title) = ApplicationNorms(a.Company, a.Title);
            return !string.Equals(a.CompanyNorm, company, StringComparison.Ordinal)
                || !string.Equals(a.TitleNorm, title, StringComparison.Ordinal);
        });

        var staleJobs = 0;
        await foreach (var batch in includeJobs ? JobBatchesAsync(db, ct) : AsyncEnumerable.Empty<List<JobNames>>())
        {
            staleJobs += batch.Count(j =>
            {
                var (company, title) = JobNorms(j.Company, j.Title);
                return !string.Equals(j.CompanyNorm, company, StringComparison.Ordinal)
                    || !string.Equals(j.TitleNorm, title, StringComparison.Ordinal);
            });
        }

        return (staleDecisions, staleApplications, staleJobs);
    }

    /// <summary>
    /// After the unique index refused the save, names the colliding rows. The new keys go into a temp table
    /// copied from Decisions, so its columns carry the same collations as the index, and are grouped there.
    /// </summary>
    private static async Task<List<string>> CollisionsUnderDatabaseCollationAsync(
        JobRadarDbContext db, List<(long Id, DecisionKey Key)> keys, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(keys.Select(k => new
        {
            k.Id,
            Scope = k.Key.Scope.ToString(),
            k.Key.CompanyNorm,
            k.Key.TitleNorm,
            Kind = k.Key.Kind.ToString(),
        }));

        // One batch (one sp_executesql call), so the temp table lives exactly as long as the query.
        // The CAST drops the IDENTITY property that SELECT INTO would otherwise copy; the other columns
        // keep the collations of Decisions, so GROUP BY compares as the unique index does (NULLs equal).
        var groups = await db.Database.SqlQueryRaw<CollisionGroup>(
            """
            SET NOCOUNT ON;
            SELECT TOP 0 CAST([Id] AS bigint) AS [Id], [Scope], [CompanyNorm], [TitleNorm], [Kind] INTO #renormalize_keys FROM [Decisions];
            INSERT INTO #renormalize_keys ([Id], [Scope], [CompanyNorm], [TitleNorm], [Kind])
            SELECT [Id], [Scope], [CompanyNorm], [TitleNorm], [Kind]
            FROM OPENJSON({0}) WITH ([Id] bigint, [Scope] nvarchar(20), [CompanyNorm] nvarchar(200), [TitleNorm] nvarchar(300), [Kind] nvarchar(20));
            SELECT MIN([Id]) AS [FirstId], STRING_AGG(CAST([Id] AS nvarchar(20)), ', ') WITHIN GROUP (ORDER BY [Id]) AS [Ids],
                   MIN([Scope]) AS [Scope], MIN([CompanyNorm]) AS [CompanyNorm], MIN([TitleNorm]) AS [TitleNorm], MIN([Kind]) AS [Kind]
            FROM #renormalize_keys
            GROUP BY [Scope], [CompanyNorm], [TitleNorm], [Kind]
            HAVING COUNT(*) > 1;
            """,
            json).ToListAsync(ct);
        return groups
            .OrderBy(g => g.FirstId)
            .Select(g =>
                $"Decisions rows {g.Ids} would collide under the database collation on " +
                $"(Scope {g.Scope}, CompanyNorm '{g.CompanyNorm}', TitleNorm {(g.TitleNorm is null ? "NULL" : $"'{g.TitleNorm}'")}, Kind {g.Kind}).")
            .ToList();
    }

    private sealed class CollisionGroup
    {
        public long FirstId { get; init; }
        public string Ids { get; init; } = "";
        public string Scope { get; init; } = "";
        public string CompanyNorm { get; init; } = "";
        public string? TitleNorm { get; init; }
        public string Kind { get; init; } = "";
    }
}
