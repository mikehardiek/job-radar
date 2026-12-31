using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using JobRadar.Data.Files;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Data.Backup;

public sealed class BackupService(Func<JobRadarDbContext> newContext)
{
    private static string ManifestPath(string name) => $"{name}/manifest.json";

    /// <summary>Every command gets 600 s (the ingest SQL rule); large tables stream for a while.</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(600);

    /// <summary>The informational version of this build (version plus git sha when available).</summary>
    public static string AppVersion { get; } =
        typeof(BackupService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public async Task<BackupManifest> ExportAsync(IFileStore store, string name, CancellationToken ct)
    {
        if (await store.ExistsAsync(ManifestPath(name), ct))
        {
            throw new BackupException($"Backup '{name}' already exists; choose another name.");
        }

        await using var db = newContext();
        db.Database.SetCommandTimeout(CommandTimeout);
        var migration = (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault()
            ?? throw new BackupException("The database has no applied migrations.");
        EnsureDatabaseMatchesCode(migration, db.Database.GetMigrations().LastOrDefault());

        var tables = new List<BackupTable>();
        var written = new List<string>();
        try
        {
            // One SNAPSHOT transaction so every table is read from the same moment (a row written between two table
            // reads appears in neither), without taking locks: the user's marks and decisions written meanwhile
            // neither wait for the export nor deadlock with it. Needs ALLOW_SNAPSHOT_ISOLATION (a migration).
            // Each table streams straight to its file, hashed on the way, never held whole in memory.
            await using (await db.Database.BeginTransactionAsync(IsolationLevel.Snapshot, ct))
            {
                foreach (var def in BackupTables.Ordered)
                {
                    var path = $"{name}/{def.FileName}";
                    written.Add(path);
                    await using var file = await store.OpenWriteAsync(path, ct);
                    var (rows, sha256) = await def.ExportAsync(db, file, ct);
                    tables.Add(new BackupTable(def.Name, rows, sha256));
                }
            }
        }
        catch
        {
            // No manifest was written, so the backup is incomplete; remove its table files.
            foreach (var path in written)
            {
                try
                {
                    await store.DeleteAsync(path, CancellationToken.None);
                }
                catch (IOException)
                {
                }
            }

            throw;
        }

        var manifest = new BackupManifest(DateTime.UtcNow, migration, tables, AppVersion);

        // The manifest goes last: its presence marks a complete backup.
        await WriteBytes(store, ManifestPath(name), JsonSerializer.SerializeToUtf8Bytes(manifest, BackupTables.JsonOptions), ct);
        return manifest;
    }

    /// <summary>
    /// Records a successful export (call it after <see cref="ExportAsync"/> returned, so the manifest is written): the time and the
    /// backup's folder replace the previous record. The app shows it, so a backup that stopped working is noticed.
    /// </summary>
    public async Task RecordSuccessAsync(DateTimeOffset at, string folder, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        await using var db = newContext();
        var row = await db.BackupStatus.SingleOrDefaultAsync(r => r.Id == 1, ct);
        if (row is null)
        {
            row = new Entities.BackupStatusRow { Id = 1 };
            db.BackupStatus.Add(row);
        }

        row.LastBackupAt = at;
        row.LastBackupFolder = folder.Length <= 1000 ? folder : folder[^1000..];
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Restores the backup and returns its manifest (so callers can report AppVersion).</summary>
    public async Task<BackupManifest> RestoreAsync(IFileStore store, string name, CancellationToken ct)
    {
        // 1. Verify every file against the manifest before touching the database.
        var manifestPath = ManifestPath(name);
        if (!await store.ExistsAsync(manifestPath, ct))
        {
            throw new BackupException($"Backup '{name}' not found (no {manifestPath}).");
        }

        BackupManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(await ReadBytes(store, manifestPath, ct), BackupTables.JsonOptions)
                ?? throw new JsonException("empty manifest");
        }
        catch (JsonException ex)
        {
            throw new BackupException($"Manifest is not valid: {ex.Message}");
        }

        ValidateManifest(manifest);

        // A backup from another schema (for example one from before Jobs existed) also lists a different table set.
        // Check the schema first, so the answer is "restore with the build that wrote it", not "no entry for Jobs".
        string? codeMigration;
        await using (var model = newContext())
        {
            codeMigration = model.Database.GetMigrations().LastOrDefault();
        }

        if (manifest.SchemaMigration != codeMigration)
        {
            var writtenBy = manifest.AppVersion is null ? "" : $" (version {manifest.AppVersion})";
            throw new BackupException(
                $"Schema mismatch: backup is at '{manifest.SchemaMigration}', but this build's latest migration is " +
                $"'{codeMigration ?? "(none)"}'. Restore it with the build that wrote it{writtenBy}: create a NEW empty database, " +
                $"run 'db migrate --to {manifest.SchemaMigration} --connection \"<new database>\"', restore into it with the same " +
                "--connection, then run 'db migrate' with this build. See docs/backup-restore.md.");
        }

        // Files are streamed (hash pass, then parse pass) rather than loaded whole; the import pass hashes
        // again, so a file changed after these checks rolls the restore back.
        var errors = new List<string>();
        var verified = new Dictionary<string, (string Path, string Sha256)>();
        foreach (var def in BackupTables.Ordered)
        {
            var entry = manifest.Tables.SingleOrDefault(t => t.Name == def.Name);
            if (entry is null)
            {
                errors.Add($"Manifest has no entry for table {def.Name}.");
                continue;
            }

            var path = $"{name}/{def.FileName}";
            if (!await store.ExistsAsync(path, ct))
            {
                errors.Add($"Missing file {path}.");
                continue;
            }

            string sha256;
            await using (var hashInput = await store.OpenReadAsync(path, ct))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashInput, ct));
            }

            if (!string.Equals(sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Checksum mismatch for {path}.");
                continue;
            }

            try
            {
                await using var countInput = await store.OpenReadAsync(path, ct);
                var rows = await def.CountRowsAsync(countInput, ct);
                if (rows != entry.Rows)
                {
                    errors.Add($"Row count mismatch for {path}: manifest {entry.Rows}, file {rows}.");
                    continue;
                }
            }
            catch (JsonException ex)
            {
                errors.Add($"{path} is not valid: {ex.Message}");
                continue;
            }

            verified[def.Name] = (path, sha256);
        }

        foreach (var extra in manifest.Tables.Where(t => BackupTables.Ordered.All(d => d.Name != t.Name)))
        {
            errors.Add($"Manifest lists unknown table {extra.Name}.");
        }

        if (errors.Count > 0)
        {
            throw new BackupException(errors);
        }

        // 2. Schema must match exactly.
        await using var db = newContext();
        db.Database.SetCommandTimeout(CommandTimeout);
        var current = (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault();
        if (current != manifest.SchemaMigration)
        {
            throw new BackupException(
                $"Schema mismatch: backup is at '{manifest.SchemaMigration}', database is at '{current ?? "(none)"}'. " +
                $"Create a NEW empty database, run 'db migrate --to {manifest.SchemaMigration} --connection \"<new database>\"', " +
                "then run this restore again with the same --connection. See docs/backup-restore.md.");
        }

        EnsureDatabaseMatchesCode(current, db.Database.GetMigrations().LastOrDefault());

        // 3 + 4. Empty check and all writes on one connection, in one transaction.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var nonEmpty = await BackupTables.NonEmptyAsync(db, ct);
            if (nonEmpty.Count > 0)
            {
                throw new BackupException($"Restore requires empty tables; not empty: {string.Join(", ", nonEmpty)}.");
            }

            foreach (var def in BackupTables.Ordered)
            {
                var (path, sha256) = verified[def.Name];
                await using var input = await store.OpenReadAsync(path, ct);
                var importedSha256 = await def.ImportAsync(db, input, ct);
                if (!string.Equals(importedSha256, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new BackupException($"{path} changed during restore; nothing was written.");
                }
            }

            await tx.CommitAsync(ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        return manifest;
    }

    /// <summary>
    /// Export and restore read and write only the columns this build's entity classes know, so they refuse
    /// unless the database's latest applied migration is this build's latest migration:
    /// an older build against a newer database would silently drop the newer columns.
    /// </summary>
    public static void EnsureDatabaseMatchesCode(string? databaseMigration, string? codeMigration)
    {
        if (databaseMigration == codeMigration)
        {
            return;
        }

        throw new BackupException(
            $"The database is at migration '{databaseMigration ?? "(none)"}' but this build's latest migration is " +
            $"'{codeMigration ?? "(none)"}'. Use the build that matches the database, or run 'db migrate' with this " +
            "build first. See docs/backup-restore.md.");
    }

    /// <summary>System.Text.Json leaves missing constructor members at their defaults, so check them here.</summary>
    private static void ValidateManifest(BackupManifest manifest)
    {
        var errors = new List<string>();
        if (manifest.CreatedAtUtc == default)
        {
            errors.Add("Manifest is missing required member 'CreatedAtUtc'.");
        }

        if (string.IsNullOrWhiteSpace(manifest.SchemaMigration))
        {
            errors.Add("Manifest is missing required member 'SchemaMigration'.");
        }

        if (manifest.Tables is null)
        {
            errors.Add("Manifest is missing required member 'Tables'.");
        }
        else
        {
            for (var i = 0; i < manifest.Tables.Count; i++)
            {
                var t = manifest.Tables[i];
                if (t is null || string.IsNullOrWhiteSpace(t.Name) || string.IsNullOrWhiteSpace(t.Sha256))
                {
                    errors.Add($"Manifest Tables[{i}] is missing 'Name' or 'Sha256'.");
                }
            }

            foreach (var dup in manifest.Tables.Where(t => t?.Name is not null).GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            {
                errors.Add($"Manifest lists table {dup.Key} more than once.");
            }
        }

        if (errors.Count > 0)
        {
            throw new BackupException(errors);
        }
    }

    private static async Task WriteBytes(IFileStore store, string path, byte[] bytes, CancellationToken ct)
    {
        await using var ms = new MemoryStream(bytes);
        await store.WriteAsync(path, ms, ct);
    }

    private static async Task<byte[]> ReadBytes(IFileStore store, string path, CancellationToken ct)
    {
        await using var stream = await store.OpenReadAsync(path, ct);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }
}
