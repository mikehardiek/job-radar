-- Seed for the end-to-end smoke test: invented companies and postings only.
-- Runs on a freshly migrated scratch database (e2e/seed.ps1). A job is in the inbox when it is open and its verdict
-- has a score (src/JobRadar.App/Inbox/InboxService.cs); one succeeded run with a snapshot makes them all "new".
-- Descriptions are stored with COMPRESS(nvarchar), which is byte-compatible with DescriptionCompression in the app
-- (GZip over UTF-16LE), so no .NET seeding step is needed.
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @now datetimeoffset = SYSUTCDATETIME();

INSERT INTO Runs (Kind, [Trigger], StartedAt, FinishedAt, State, SnapshotGeneratedAt, ManifestCountsJson, SchemaVersion,
                  SchemaColumnsJson, ArchivePending)
VALUES ('nightly', 'schedule', DATEADD(hour, -6, @now), DATEADD(hour, -5, @now), 'succeeded', DATEADD(hour, -7, @now),
        N'{}', N'e2e', N'[]', 0);

DECLARE @jobs TABLE (
    AtsId varchar(50) COLLATE Latin1_General_100_BIN2_UTF8, Company nvarchar(200), CompanyNorm nvarchar(200), Title nvarchar(200), TitleNorm nvarchar(200),
    Location nvarchar(200), Workplace varchar(10), SalarySummary nvarchar(200), PostedDaysAgo int, Score int,
    Reasons nvarchar(max), Description nvarchar(max));

INSERT INTO @jobs VALUES
 ('e2e-1', N'Northwind Lattice', N'northwind lattice', N'Platform Engineer, Build Systems', N'platform engineer, build systems',
  N'Remote, United States', 'Remote', N'$135,000 - $155,000 a year', 1, 92,
  N'["stack hits Python, Kubernetes (+20)", "salary published (+5)"]',
  N'<p>Northwind Lattice is hiring a platform engineer to own the build farm and the deploy pipeline.</p>'
  + N'<ul><li>Python services</li><li>Kubernetes deployments</li><li>Caching for faster builds</li></ul>'),
 ('e2e-2', N'Bluefin Orchard', N'bluefin orchard', N'Backend Developer, Payments', N'backend developer, payments',
  N'Remote, United States', 'Remote', NULL, 2, 85,
  N'["stack hits Python (+10)"]',
  N'<p>Bluefin Orchard builds payment tools for small farms. You will write Python APIs over PostgreSQL.</p>'),
 ('e2e-3', N'Copperleaf Systems', N'copperleaf systems', N'Software Engineer, Data Tools', N'software engineer, data tools',
  N'Remote, United States', 'Remote', NULL, 3, 70,
  N'["role fit (+5)"]',
  N'<p>Copperleaf Systems makes reporting tools. Work on ingestion jobs and a small React front end.</p>');

INSERT INTO Jobs (AtsType, AtsId, Tenant, Url, ApplyUrl, Company, CompanyNorm, Title, TitleNorm, Location,
                  LocationLabelsJson, LocationCountriesJson, CountryIso, Workplace, SalarySummary, PostedAt, IsStale,
                  FirstSeen, AgeUnknown, StapplyLastSeen, StapplyLastSeenSnapshot, StapplyMisses, Status, IsGroupKeeper, RowHash)
SELECT 'greenhouse', AtsId, 'e2e', N'https://example.com/jobs/' + AtsId, N'https://example.com/apply/' + AtsId,
       Company, CompanyNorm, Title, TitleNorm, Location, N'[]', N'["US"]', 'US', Workplace, SalarySummary,
       DATEADD(day, -PostedDaysAgo, @now), 0, DATEADD(hour, -5, @now), 0, @now, @now, 0, 'open', 1,
       LOWER(CONVERT(char(64), HASHBYTES('SHA2_256', AtsId), 2))
FROM @jobs;

INSERT INTO JobDescriptions (JobId, Compressed, DescriptionHash, [Length], RemotePhraseHit, FetchFailed, FetchedAt)
SELECT j.Id, COMPRESS(s.Description), LOWER(CONVERT(char(64), HASHBYTES('SHA2_256', s.Description), 2)),
       LEN(s.Description), 0, 0, @now
FROM Jobs j JOIN @jobs s ON s.AtsId = j.AtsId;

INSERT INTO Verdicts (JobId, State, Score, ScoreReasonsJson, UpdatedAt)
SELECT j.Id, 'kept', s.Score, s.Reasons, @now
FROM Jobs j JOIN @jobs s ON s.AtsId = j.AtsId;

-- One tracked application, as Claude's connector would leave it (the web app only shows it): a manual posting copy,
-- status Interviewing, with a note, a form answer and a small resume PDF.
DECLARE @postingText nvarchar(max) =
    N'Harborview Instruments needs a senior backend engineer to own the telemetry pipeline for its field sensors.';
INSERT INTO PostingCopies (JobId, Source, Url, ApplyUrl, Title, TitleNorm, Company, CompanyNorm, Location, PaySummary,
                           DescriptionHtml, DescriptionText, DescriptionHash, CapturedAt)
VALUES (NULL, 'manual', N'https://example.com/postings/harborview-senior-backend', NULL, N'Senior Backend Engineer',
        N'senior backend engineer', N'Harborview Instruments', N'harborview instruments', N'Remote, United States', NULL,
        N'<p>' + @postingText + N'</p>', @postingText,
        LOWER(CONVERT(char(64), HASHBYTES('SHA2_256', @postingText), 2)), DATEADD(day, -10, @now));
DECLARE @copyId bigint = SCOPE_IDENTITY();

DECLARE @applied date = CAST(DATEADD(day, -10, @now) AS date);
DECLARE @interviewing date = CAST(DATEADD(day, -3, @now) AS date);
INSERT INTO Applications (JobId, Company, CompanyNorm, Title, TitleNorm, Status, ResumeVariant, AppliedOn,
                          StatusChangedOn, Url, PostingCopyId, Source)
VALUES (NULL, N'Harborview Instruments', N'harborview instruments', N'Senior Backend Engineer', N'senior backend engineer',
        'Interviewing', N'platform', @applied, @interviewing, N'https://example.com/postings/harborview-senior-backend',
        @copyId, N'ui');
DECLARE @appId bigint = SCOPE_IDENTITY();

INSERT INTO ApplicationNotes (ApplicationId, [On], [Text], CreatedAt, UpdatedAt)
VALUES (@appId, @interviewing, N'Recruiter screen booked.', @now, @now);

INSERT INTO ApplicationAnswers (ApplicationId, Position, Question, Answer, CreatedAt, UpdatedAt)
VALUES (@appId, 0, N'Why this team?', N'Build tooling is the work I enjoy most.', @now, @now);

DECLARE @pdf varbinary(max) =
    CAST('%PDF-1.4' + CHAR(10) + '1 0 obj' + CHAR(10) + '<< /Type /Catalog >>' + CHAR(10) + 'endobj' + CHAR(10)
         + 'trailer' + CHAR(10) + '<< /Root 1 0 R >>' + CHAR(10) + '%%EOF' + CHAR(10) AS varbinary(max));
INSERT INTO ApplicationFiles (ApplicationId, Kind, FileName, ContentType, SizeBytes, Sha256, Content, UploadedAt)
VALUES (@appId, 'resume', N'resume.pdf', 'application/pdf', DATALENGTH(@pdf),
        LOWER(CONVERT(char(64), HASHBYTES('SHA2_256', @pdf), 2)), @pdf, DATEADD(day, -10, @now));

COMMIT;
