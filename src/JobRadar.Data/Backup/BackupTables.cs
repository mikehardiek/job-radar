using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using JobRadar.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Data.Backup;

/// <summary>One backed-up table: how to read it deterministically and how to write it back.</summary>
public abstract class BackupTableDef(Type entityType, string name, bool hasIdentity)
{
    public Type EntityType { get; } = entityType;
    public string Name { get; } = name;
    public bool HasIdentity { get; } = hasIdentity;
    public string FileName => Name + ".json";

    /// <summary>Streams the table to <paramref name="output"/> and returns its row count and SHA-256.</summary>
    internal abstract Task<(int Rows, string Sha256)> ExportAsync(JobRadarDbContext db, Stream output, CancellationToken ct);

    /// <summary>Parses the whole file without keeping it; throws <see cref="JsonException"/> when it is not valid.</summary>
    internal abstract Task<int> CountRowsAsync(Stream input, CancellationToken ct);

    internal abstract Task<bool> AnyAsync(JobRadarDbContext db, CancellationToken ct);

    /// <summary>Inserts the file's rows in batches and returns the SHA-256 of the bytes it read.</summary>
    internal abstract Task<string> ImportAsync(JobRadarDbContext db, Stream input, CancellationToken ct);
}

internal sealed class BackupTableDef<T>(string name, bool hasIdentity, Expression<Func<T, object>> key, Func<T, long>? rowBytes = null,
    Expression<Func<T, object>>? thenKey = null)
    : BackupTableDef(typeof(T), name, hasIdentity) where T : class
{
    // Utf8JsonWriter buffers internally; flush once this much is pending so memory stays flat.
    private const int FlushThreshold = 64 * 1024;

    internal override async Task<(int Rows, string Sha256)> ExportAsync(JobRadarDbContext db, Stream output, CancellationToken ct)
    {
        // Same writer settings as JsonSerializer.SerializeToUtf8Bytes(list, JsonOptions), so the bytes are
        // identical to the whole-list format: compact, the options' encoder, no BOM.
        using var hashing = new HashingStream(output);
        var rows = 0;
        await using (var writer = new Utf8JsonWriter(hashing, new JsonWriterOptions { Encoder = BackupTables.JsonOptions.Encoder, Indented = false }))
        {
            writer.WriteStartArray();
            // Removed rows are backed up too.
            var ordered = db.Set<T>().IgnoreQueryFilters().AsNoTracking().OrderBy(key);
            await foreach (var row in (thenKey is null ? ordered : ordered.ThenBy(thenKey)).AsAsyncEnumerable().WithCancellation(ct))
            {
                BackupTables.ValidateStrings(Name, [row]);
                JsonSerializer.Serialize(writer, row, BackupTables.JsonOptions);
                rows++;
                if (writer.BytesPending > FlushThreshold)
                {
                    await writer.FlushAsync(ct);
                }
            }

            writer.WriteEndArray();
            await writer.FlushAsync(ct);
        }

        return (rows, hashing.FinishHash());
    }

    internal override async Task<int> CountRowsAsync(Stream input, CancellationToken ct)
    {
        var rows = 0;
        await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<T?>(input, BackupTables.JsonOptions, ct))
        {
            if (row is null)
            {
                throw new JsonException($"row {rows} is null.");
            }

            rows++;
        }

        return rows;
    }

    internal override Task<bool> AnyAsync(JobRadarDbContext db, CancellationToken ct)
        => db.Set<T>().IgnoreQueryFilters().AnyAsync(ct);

    // Table names are compile-time constants from BackupTables, never user input.
#pragma warning disable EF1002
    internal override async Task<string> ImportAsync(JobRadarDbContext db, Stream input, CancellationToken ct)
    {
        using var hashing = new HashingStream(input);
        db.ChangeTracker.Clear();
        var table = $"[{Name}]";
        if (HasIdentity)
        {
            await db.Database.ExecuteSqlRawAsync($"SET IDENTITY_INSERT {table} ON", ct);
        }

        try
        {
            var batch = new List<T>(BackupTables.RestoreBatchSize);
            long batchBytes = 0;
            await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<T?>(hashing, BackupTables.JsonOptions, ct))
            {
                var next = row ?? throw new BackupException($"{FileName} has a null row.");
                var nextBytes = rowBytes?.Invoke(next) ?? 0;
                // Close the batch first when this row would push it past a bound, so a batch of files stays under the byte limit.
                if (batch.Count > 0 && BackupTables.RestoreBatchIsFull(batch.Count, batchBytes, nextBytes))
                {
                    await SaveBatchAsync(db, batch, ct);
                    batchBytes = 0;
                }

                batch.Add(next);
                batchBytes += nextBytes;
            }

            await SaveBatchAsync(db, batch, ct);
        }
        finally
        {
            if (HasIdentity)
            {
                await db.Database.ExecuteSqlRawAsync($"SET IDENTITY_INSERT {table} OFF", ct);
            }
        }

        // The deserializer may stop at the closing bracket; hash any trailing bytes too.
        await hashing.CopyToAsync(Stream.Null, ct);
        return hashing.FinishHash();
    }
#pragma warning restore EF1002

    private static async Task SaveBatchAsync(JobRadarDbContext db, List<T> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }

        db.Set<T>().AddRange(batch);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        batch.Clear();
    }
}

public static class BackupTables
{
    private static readonly System.Text.UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    private static readonly ConcurrentDictionary<Type, (PropertyInfo? Id, PropertyInfo[] Strings)> StringProperties = new();

    /// <summary>Restore inserts each table in batches of this many rows.</summary>
    public const int RestoreBatchSize = 5_000;

    /// <summary>Tables that hold binary files (ApplicationFiles) are also restored in batches of at most this many bytes.</summary>
    public const long RestoreBatchBytes = 50L * 1024 * 1024;

    /// <summary>
    /// True when a batch of <paramref name="rows"/> rows and <paramref name="bytes"/> bytes must be written before adding a
    /// row of <paramref name="nextRowBytes"/>. A row bigger than the limit still goes through, alone.
    /// </summary>
    public static bool RestoreBatchIsFull(int rows, long bytes, long nextRowBytes)
        => rows >= RestoreBatchSize || (rows > 0 && bytes + nextRowBytes > RestoreBatchBytes);

    /// <summary>
    /// JSON/UTF-8 would silently replace unpaired surrogates, and the hash would then cover the
    /// altered bytes. Fail loudly instead, naming the table, row Id and column.
    /// </summary>
    public static void ValidateStrings(string table, IEnumerable<object> rows)
    {
        foreach (var row in rows)
        {
            var (idProperty, strings) = StringProperties.GetOrAdd(row.GetType(), static type =>
                (type.GetProperty("Id"), type.GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanRead).ToArray()));
            foreach (var prop in strings)
            {
                if (prop.GetValue(row) is not string value)
                {
                    continue;
                }

                try
                {
                    Strict.GetByteCount(value);
                }
                catch (System.Text.EncoderFallbackException)
                {
                    throw new BackupException(
                        $"Cannot back up table {table}, row Id {idProperty?.GetValue(row)}, column {prop.Name}: invalid (unpaired surrogate) character.");
                }
            }
        }
    }

    /// <summary>Backed-up tables in restore order (parents before children).</summary>
    public static IReadOnlyList<BackupTableDef> Ordered { get; } =
    [
        new BackupTableDef<ProfileRow>("Profiles", hasIdentity: false, x => x.Id),
        new BackupTableDef<DecisionRow>("Decisions", hasIdentity: true, x => x.Id),
        // Every column except DescriptionMd5 (see JsonOptions), so the next run refetches descriptions.
        new BackupTableDef<JobRow>("Jobs", hasIdentity: true, x => x.Id),
        // Every stored model call costs money to rebuild.
        new BackupTableDef<ScreeningRow>("Screenings", hasIdentity: true, x => x.Id),
        // Membership of the prefilter audit: the audited rows point at paid calls.
        new BackupTableDef<PrefilterAuditRow>("PrefilterAudits", hasIdentity: true, x => x.Id),
        // Eval calls that leave no Screenings row: the budget counts them.
        new BackupTableDef<EvalSpendRow>("EvalSpend", hasIdentity: true, x => x.Id),
        // Hours of polite fetching to rebuild, and a gone job cannot be rebuilt at all.
        new BackupTableDef<WorkdayDetailRow>("WorkdayDetails", hasIdentity: false, x => x.JobId),
        new BackupTableDef<RunRow>("Runs", hasIdentity: true, x => x.Id),
        new BackupTableDef<GuardBaselineRow>("GuardBaselines", hasIdentity: true, x => x.Id),
        // Copies are what the user saw when marking or applying; the job may be gone, so they cannot be rebuilt.
        new BackupTableDef<PostingCopyRow>("PostingCopies", hasIdentity: true, x => x.Id),
        new BackupTableDef<JobActionRow>("JobActions", hasIdentity: false, x => x.JobId),
        new BackupTableDef<ApplicationRow>("Applications", hasIdentity: true, x => x.Id),
        new BackupTableDef<ApplicationAnswerRow>("ApplicationAnswers", hasIdentity: true, x => x.Id),
        new BackupTableDef<ApplicationNoteRow>("ApplicationNotes", hasIdentity: true, x => x.Id),
        // Resumes and cover letters: batched by bytes on restore (A7).
        new BackupTableDef<ApplicationFileRow>("ApplicationFiles", hasIdentity: true, x => x.Id, x => x.Content.LongLength),
        new BackupTableDef<ApplicationContactRow>("ApplicationContacts", hasIdentity: true, x => x.Id),
        new BackupTableDef<InterviewRoundRow>("InterviewRounds", hasIdentity: true, x => x.Id),
        // Composite key: ordered by round, then contact.
        new BackupTableDef<InterviewRoundContactRow>("InterviewRoundContacts", hasIdentity: false, x => x.RoundId, thenKey: x => x.ContactId),
        new BackupTableDef<PrepDocumentRow>("PrepDocuments", hasIdentity: false, x => x.ApplicationId),
        // What the connector changed, with the previous values: no foreign keys, so it can come last.
        new BackupTableDef<ChangeLogRow>("ChangeLog", hasIdentity: true, x => x.Id),
    ];

    /// <summary>Entity types deliberately excluded from backups (derived, recomputable or run-scoped data).</summary>
    public static IReadOnlyList<Type> NotBackedUp { get; } =
    [
        typeof(JobDescriptionRow),
        typeof(VerdictRow),
        typeof(VerdictChangeRow),
        typeof(JobPayRow),
        typeof(TenantCountRow),
        typeof(IngestStageJobRow),
        typeof(IngestStageDescriptionRow),
        typeof(IngestStagePresenceRow),
        typeof(IngestStatusRow),
        // Where the last backup went: a fact about this database, not data to carry to another.
        typeof(BackupStatusRow),
        // Still-listed checks: trusted for a day only, and rebuilt by the next run's check.
        typeof(ListingCheckRow),
        // Formatted postings: fetched again by the next run's check.
        typeof(PostingFormatRow),
    ];

    /// <summary>Names of the backed-up tables that hold at least one row, in <see cref="Ordered"/> order.</summary>
    public static async Task<IReadOnlyList<string>> NonEmptyAsync(JobRadarDbContext db, CancellationToken ct)
    {
        var nonEmpty = new List<string>();
        foreach (var def in Ordered)
        {
            if (await def.AnyAsync(db, ct))
            {
                nonEmpty.Add(def.Name);
            }
        }

        return nonEmpty;
    }

    /// <summary>
    /// Compact, culture-invariant, enums as strings, UTC times, DateTimeOffset with its offset, raw UTF-8 bytes
    /// (no BOM). JobRow.DescriptionMd5 is not part of the format: never written, and rejected on restore.
    /// </summary>
    internal static JsonSerializerOptions JsonOptions { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(static info =>
        {
            if (info.Type == typeof(JobRow))
            {
                var md5 = info.Properties.Single(p => p.Name == nameof(JobRow.DescriptionMd5));
                info.Properties.Remove(md5);
            }
        });

        // Unknown fields (for example from a newer version) fail restore instead of being dropped silently.
        var options = new JsonSerializerOptions
        {
            WriteIndented = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = resolver,
        };
        // Integer tokens such as "Status":7 would map to whatever member has that value.
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        options.Converters.Add(new UtcDateTimeConverter());
        return options;
    }

    private sealed class UtcDateTimeConverter : JsonConverter<DateTime>
    {
        private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => DateTime.Parse(reader.GetString()!, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
            writer.WriteStringValue(utc.ToString(Format, CultureInfo.InvariantCulture));
        }
    }
}
