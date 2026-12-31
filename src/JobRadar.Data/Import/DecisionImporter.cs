using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Text;
using JobRadar.Data.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Data.Import;

public static class DecisionImporter
{
    private static readonly IReadOnlySet<string> KnownKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "scope", "company", "title", "kind", "reason", "date", "revisit",
    };

    private sealed record Key(DecisionScope Scope, string CompanyNorm, string? TitleNorm, DecisionKind Kind);

    /// <summary>
    /// Duplicate detection must agree with the unique index, which compares under the database collation,
    /// not ordinally. See <see cref="CollationLikeComparer"/> for the remaining gaps;
    /// a pair it misses is caught on save as a unique-index error.
    /// </summary>
    private sealed class CollationKeyComparer : IEqualityComparer<Key>
    {
        public static readonly CollationKeyComparer Instance = new();

        private static readonly StringComparer Text = CollationLikeComparer.Instance;

        private static bool Same(string? x, string? y)
            => x is null ? y is null : y is not null && Text.Equals(x, y);

        public bool Equals(Key? x, Key? y)
            => x is not null && y is not null && x.Scope == y.Scope && x.Kind == y.Kind
               && Same(x.CompanyNorm, y.CompanyNorm) && Same(x.TitleNorm, y.TitleNorm);

        public int GetHashCode(Key k)
            => HashCode.Combine(k.Scope, k.Kind, Text.GetHashCode(k.CompanyNorm), k.TitleNorm is null ? 0 : Text.GetHashCode(k.TitleNorm));
    }

    public static async Task<ImportResult> ImportAsync(JobRadarDbContext db, Stream json, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(json, cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            return new ImportResult(0, 0, [$"Invalid JSON: {ex.Message}"]);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("decisions", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return new ImportResult(0, 0, ["Expected an object with a \"decisions\" array."]);
            }

            var extra = doc.RootElement.EnumerateObject().Select(p => p.Name).Where(n => n != "decisions").ToList();
            if (extra.Count > 0)
            {
                return new ImportResult(0, 0,
                    [$"Unknown top-level member(s) {string.Join(", ", extra.Select(n => $"'{n}'"))} (expected only \"decisions\")."]);
            }

            var errors = new List<string>();
            var rows = new List<DecisionRow>();
            var index = 0;
            foreach (var entry in list.EnumerateArray())
            {
                var row = Parse(entry, index, errors);
                if (row is not null)
                {
                    rows.Add(row);
                }

                index++;
            }

            if (errors.Count > 0)
            {
                return new ImportResult(0, 0, errors);
            }

            var seen = (await db.Decisions
                    .Select(d => new { d.Scope, d.CompanyNorm, d.TitleNorm, d.Kind })
                    .ToListAsync(ct))
                .Select(d => new Key(d.Scope, d.CompanyNorm, d.TitleNorm, d.Kind))
                .ToHashSet(CollationKeyComparer.Instance);

            var added = 0;
            var skipped = 0;
            foreach (var row in rows)
            {
                if (seen.Add(new Key(row.Scope, row.CompanyNorm, row.TitleNorm, row.Kind)))
                {
                    db.Decisions.Add(row);
                    added++;
                }
                else
                {
                    skipped++;
                }
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.GetBaseException() is SqlException { Number: 2601 or 2627 } sql)
            {
                // Two names the database collation treats as equal that the in-memory comparer did not
                // (for example a ligature and its two-letter spelling). The transaction rolls back on dispose.
                return new ImportResult(0, 0,
                [
                    "Refused: two decisions (in the file, or one in the file and one already stored) are equal under the " +
                    $"database collation, so the unique index rejected them and nothing was written ({sql.Message})",
                ]);
            }

            await tx.CommitAsync(ct);
            return new ImportResult(added, skipped, []);
        }
    }

    private static DecisionRow? Parse(JsonElement e, int i, List<string> errors)
    {
        var before = errors.Count;
        void Err(string m) => errors.Add($"decisions[{i}]: {m}");

        if (e.ValueKind != JsonValueKind.Object)
        {
            Err("entry must be an object.");
            return null;
        }

        var entry = JsonEntry.Create(e, KnownKeys, Err);
        var rawScope = entry.Str("scope");
        var rawKind = entry.Str("kind");
        var rawCompany = entry.Str("company");
        var rawTitle = entry.Str("title");
        var reason = entry.Str("reason");
        var rawDate = entry.Str("date");
        var revisit = entry.Str("revisit");

        DecisionScope? scope = rawScope?.Trim().ToLowerInvariant() switch
        {
            "company" => DecisionScope.Company,
            "req" => DecisionScope.Req,
            _ => null,
        };
        if (scope is null && !entry.WasWrongKind("scope"))
        {
            Err($"unknown scope '{rawScope}' (expected company or req).");
        }

        DecisionKind? kind = rawKind?.Trim().ToLowerInvariant() switch
        {
            "exclude" => DecisionKind.Exclude,
            "fit" => DecisionKind.Fit,
            "note" => DecisionKind.Note,
            "reposting" => DecisionKind.Reposting,
            _ => null,
        };
        if (kind is null && !entry.WasWrongKind("kind"))
        {
            Err($"unknown kind '{rawKind}' (expected exclude, fit, note or reposting).");
        }

        var company = rawCompany?.Trim() ?? "";
        var companyNorm = Normalize.Company(company);
        if (companyNorm.Length == 0)
        {
            if (!entry.WasWrongKind("company"))
            {
                Err("company is missing or normalizes to empty.");
            }
        }
        else if (company.Length > 200)
        {
            Err("company is longer than 200 characters.");
        }

        if (string.IsNullOrWhiteSpace(reason) && !entry.WasWrongKind("reason"))
        {
            Err("reason is required.");
        }

        string? title = null;
        string? titleNorm = null;
        if (scope == DecisionScope.Req)
        {
            title = rawTitle?.Trim();
            titleNorm = string.IsNullOrEmpty(title) ? null : Normalize.Title(title);
            if (string.IsNullOrEmpty(titleNorm))
            {
                if (!entry.WasWrongKind("title"))
                {
                    Err("a req decision requires a title.");
                }
            }
            else if (title!.Length > 300)
            {
                Err("title is longer than 300 characters.");
            }
        }
        // An empty or whitespace title on a company decision is treated as absent;
        // a title of the wrong kind was already reported by Str.
        else if (scope == DecisionScope.Company && !string.IsNullOrWhiteSpace(rawTitle))
        {
            Err("a company decision must not have a title (use scope req for a specific role).");
        }

        DateOnly? date = null;
        if (rawDate is not null)
        {
            if (DateOnly.TryParseExact(rawDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                date = d;
            }
            else
            {
                Err($"bad date '{rawDate}' (expected yyyy-MM-dd).");
            }
        }

        if (revisit?.Length > 200)
        {
            Err("revisit is longer than 200 characters.");
        }

        if (errors.Count > before)
        {
            return null;
        }

        return new DecisionRow
        {
            Scope = scope!.Value, Company = company, CompanyNorm = companyNorm, Title = title, TitleNorm = titleNorm,
            Kind = kind!.Value, Reason = reason!, Date = date, Revisit = revisit,
        };
    }
}
