using DuckDB.NET.Data;

namespace JobRadar.Tests.Ingest;

/// <summary>Writes schema 2.0 slice fixtures with DuckDB COPY (SELECT ...) TO ... (FORMAT parquet). Synthetic data only.</summary>
internal static class ParquetFixture
{
    /// <summary>Schema 2.0 columns and their types.</summary>
    public static readonly (string Name, string Type)[] Columns =
    [
        ("global_id", "VARCHAR"), ("uuid", "VARCHAR"), ("url", "VARCHAR"), ("title", "VARCHAR"), ("company", "VARCHAR"),
        ("ats_type", "VARCHAR"), ("ats_id", "VARCHAR"), ("location", "VARCHAR"), ("country_iso", "VARCHAR"),
        ("region", "VARCHAR"), ("language", "VARCHAR"), ("lat", "DOUBLE"), ("lon", "DOUBLE"), ("is_remote", "BOOLEAN"),
        ("salary_min", "DOUBLE"), ("salary_max", "DOUBLE"), ("salary_currency", "VARCHAR"), ("salary_period", "VARCHAR"),
        ("salary_summary", "VARCHAR"), ("employment_type", "VARCHAR"), ("department", "VARCHAR"), ("team", "VARCHAR"),
        ("description", "VARCHAR"), ("posted_at", "VARCHAR"), ("requisition_id", "VARCHAR"), ("apply_url", "VARCHAR"),
        ("commitment", "VARCHAR"), ("fetched_at", "VARCHAR"), ("source_created_at", "VARCHAR"),
        ("source_updated_at", "VARCHAR"), ("application_deadline", "VARCHAR"), ("experience", "BIGINT"),
        ("workplace_type", "VARCHAR"), ("locations", "VARCHAR"), ("compensation_components", "VARCHAR"),
        ("workload_percentages", "VARCHAR"), ("job_category", "VARCHAR"), ("engagement_type", "VARCHAR"),
        ("education_requirements", "VARCHAR"), ("skill_requirements", "VARCHAR"), ("raw", "VARCHAR"), ("is_stale", "BOOLEAN"),
    ];

    /// <summary>
    /// Writes the rows (column name to value; absent columns are NULL) to <paramref name="path"/>.
    /// <paramref name="select"/> shapes the exported projection over table <c>t</c>, e.g. to drop or retype a column.
    /// </summary>
    public static void Write(string path, IEnumerable<IReadOnlyDictionary<string, object?>> rows, string select = "SELECT * FROM t")
    {
        using var conn = new DuckDBConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, $"CREATE TABLE t ({string.Join(", ", Columns.Select(c => $"{c.Name} {c.Type}"))})");

        var insert = $"INSERT INTO t VALUES ({string.Join(", ", Columns.Select(_ => "?"))})";
        foreach (var row in rows)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = insert;
            foreach (var (name, _) in Columns)
                cmd.Parameters.Add(new DuckDBParameter(row.TryGetValue(name, out var v) && v is not null ? v : DBNull.Value));
            cmd.ExecuteNonQuery();
        }
        Exec(conn, $"COPY ({select}) TO '{path.Replace("'", "''")}' (FORMAT parquet)");
    }

    public static void WriteTenantStatus(string path, IEnumerable<(string Ats, string Slug, string Name, string Status)> rows)
    {
        using var conn = new DuckDBConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, "CREATE TABLE t (ats VARCHAR, slug VARCHAR, name VARCHAR, url VARCHAR, status VARCHAR, jobs BIGINT, error VARCHAR, run_started_at VARCHAR, checked_at VARCHAR)");
        foreach (var r in rows)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO t (ats, slug, name, status, jobs) VALUES (?, ?, ?, ?, 1)";
            cmd.Parameters.Add(new DuckDBParameter(r.Ats));
            cmd.Parameters.Add(new DuckDBParameter(r.Slug));
            cmd.Parameters.Add(new DuckDBParameter(r.Name));
            cmd.Parameters.Add(new DuckDBParameter(r.Status));
            cmd.ExecuteNonQuery();
        }
        Exec(conn, $"COPY (SELECT * FROM t) TO '{path.Replace("'", "''")}' (FORMAT parquet)");
    }

    private static void Exec(DuckDBConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
