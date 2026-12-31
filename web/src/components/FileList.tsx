type FileKind = 'resume' | 'cover_letter' | 'other';

const kindLabels: Record<FileKind, string> = {
  resume: 'Resume',
  cover_letter: 'Cover letter',
  other: 'Other',
};

export interface FileInfo {
  id: number;
  kind: string;
  fileName: string;
  sizeBytes: number;
  uploadedAt: string;
}

function sizeText(bytes: number): string {
  return bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1024))} KB`;
}

interface Props {
  applicationId: number;
  files: FileInfo[];
}

/** The application's files as download links. Files are attached and removed through Claude's connector. */
export default function FileList({ applicationId, files }: Props) {
  return (
    <div className="files">
      {files.length === 0 && <p className="empty">No files yet.</p>}
      <ul className="plain-list">
        {files.map((f) => (
          <li key={f.id} className="file-row">
            <span className="file-kind">{kindLabels[f.kind as FileKind] ?? f.kind}</span>
            <a href={`/api/applications/${applicationId}/files/${f.id}`}>{f.fileName}</a>
            <span className="muted">{sizeText(f.sizeBytes)}</span>
          </li>
        ))}
      </ul>
    </div>
  );
}
