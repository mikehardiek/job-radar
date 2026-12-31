import type { MouseEvent, ReactNode } from 'react';
import { Link } from 'react-router';
import { Tags, checkedText } from './JobRow';
import type { RowItem } from './JobRow';

interface Props {
  item: RowItem;
  /** The job open in the pane beside the list (PC layout only). */
  selected?: boolean;
  /** Given in the PC layout: a plain click on the title selects the job instead of leaving the list. */
  onSelect?: (jobId: number) => void;
  /** The row's one action (Pass); the row does not know what it does. */
  children?: ReactNode;
}

/** "today", "1d", "6d". */
export function shortAge(days: number): string {
  return days <= 0 ? 'today' : `${days}d`;
}

/** An Inbox row built for skimming: the score at the left, then title, pay and company; the rest small. */
export default function InboxRow({ item, selected, onSelect, children }: Props) {
  function click(e: MouseEvent<HTMLAnchorElement>) {
    // A modifier or middle click keeps the link's normal behaviour (a new tab).
    if (!onSelect || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
    e.preventDefault();
    onSelect(item.jobId);
  }
  return (
    <li className="inbox-row" aria-current={selected ? 'true' : undefined}>
      <div className="inbox-score" aria-label={`Score ${item.score}`}>
        {item.score}
      </div>
      <div className="inbox-main">
        <div className="inbox-line">
          <Link to={`/jobs/${item.jobId}`} className="inbox-title" onClick={click}>
            {item.title}
          </Link>
          {item.pay ? <span className="inbox-pay">{item.pay}</span> : <span className="inbox-nopay">No pay listed</span>}
        </div>
        <div className="inbox-company">{item.company}</div>
        <div className="inbox-meta">
          {item.isNew && <span className="pill-new">New</span>}
          {item.location && <span>{item.location}</span>}
          {item.ageDays != null && <span>{shortAge(item.ageDays)}</span>}
        </div>
        <Tags stackHits={item.stackHits} flags={item.flags} />
        {item.closed && <p className="job-closed">closed since you saw it</p>}
        {item.takenDownAt && <p className="job-closed">taken down (checked {checkedText(item.takenDownAt)})</p>}
      </div>
      {children && <div className="inbox-actions">{children}</div>}
    </li>
  );
}
