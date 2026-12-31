import type { ReactNode } from 'react';
import { Link } from 'react-router';

export interface RowItem {
  jobId: number;
  score: number;
  title: string;
  company: string;
  location?: string | null;
  pay?: string | null;
  ageDays?: number | null;
  stackHits: string[];
  flags: string[];
  isNew: boolean;
  closed: boolean;
  /** When a check found the posting taken down; absent or null while it is listed. */
  takenDownAt?: string | null;
}

interface Props {
  item: RowItem;
  /** The action buttons; the row does not know what they do. */
  children?: ReactNode;
}

export function ageText(days: number): string {
  if (days <= 0) return 'Posted today';
  return days === 1 ? 'Posted 1 day ago' : `Posted ${days} days ago`;
}

/** The check time of a taken-down posting, in the user's locale. */
export function checkedText(iso: string): string {
  return new Date(iso).toLocaleString();
}

export function Tags({ stackHits, flags }: { stackHits: string[]; flags: string[] }) {
  return (
    <>
      {stackHits.length > 0 && (
        <ul className="tags" aria-label="Stack hits">
          {stackHits.map((s) => (
            <li key={s} className="tag">
              {s}
            </li>
          ))}
        </ul>
      )}
      {flags.length > 0 && (
        <ul className="tags" aria-label="Flags">
          {flags.map((f) => (
            <li key={f} className="tag tag-flag">
              {f}
            </li>
          ))}
        </ul>
      )}
    </>
  );
}

export default function JobRow({ item, children }: Props) {
  const place = [item.company, item.location].filter(Boolean).join(' | ');
  const payAge = [item.pay, item.ageDays != null ? ageText(item.ageDays) : null].filter(Boolean).join(' | ');
  return (
    <li className="job-row">
      <div className="job-score" aria-label={`Score ${item.score}`}>
        {item.score}
      </div>
      <div className="job-main">
        <h2 className="job-title">
          <Link to={`/jobs/${item.jobId}`}>{item.title}</Link>
          {item.isNew && <span className="badge badge-new">New</span>}
        </h2>
        <p className="job-meta">{place}</p>
        {payAge && <p className="job-meta">{payAge}</p>}
        {item.closed && <p className="job-closed">closed since you saw it</p>}
        {item.takenDownAt && <p className="job-closed">taken down (checked {checkedText(item.takenDownAt)})</p>}
        <Tags stackHits={item.stackHits} flags={item.flags} />
        {children && <div className="job-actions">{children}</div>}
      </div>
    </li>
  );
}
