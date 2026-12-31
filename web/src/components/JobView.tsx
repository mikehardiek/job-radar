import { Link } from 'react-router';
import { graphql } from '../gql';
import type { JobDetailQuery } from '../gql/graphql';
import { Tags, ageText, checkedText } from './JobRow';
import type { ActionKind, useJobActions } from '../useJobActions';

export const JobQuery = graphql(`
  query JobDetail($id: Long!) {
    job(id: $id) {
      item {
        jobId
        score
        title
        company
        location
        pay
        ageDays
        stackHits
        flags
        isNew
        closed
        takenDownAt
      }
      descriptionHtml
      reasons {
        text
        points
      }
      facts {
        label
        value
      }
      url
      applyUrl
      state
      applicationId
    }
  }
`);

export type LoadedJob = NonNullable<JobDetailQuery['job']>;
export type JobActions = ReturnType<typeof useJobActions>;

const stateLabels = {
  NEW: 'In your inbox',
  INTERESTED: 'On your shortlist',
  PASSED: 'Passed',
  APPLIED: 'Applied',
} as const;

/** Only http and https links are followed; anything else is not offered. */
function safeHref(url: string | null | undefined): string | null {
  return url && /^https?:\/\//i.test(url) ? url : null;
}

interface Props {
  job: LoadedJob;
  actions: JobActions;
  /** Ids of the loaded rows of the same company, hidden too when this company is passed. */
  sameCompany?: () => number[];
  /** Called as a sorting button is pressed, before the action is sent (the Inbox jumps to the next job here). */
  onAction?: (kind: ActionKind) => void;
  /** The job title's heading level: 1 on the job page, 2 in the Inbox pane. */
  headingLevel?: 1 | 2;
}

/** What the job page shows for a loaded job; it fetches nothing itself. */
export default function JobView({ job, actions, sameCompany, onAction, headingLevel = 1 }: Props) {
  const { item } = job;
  const place = [item.company, item.location].filter(Boolean).join(' | ');
  const busy = actions.pending.has(item.jobId);
  const posting = safeHref(job.url);
  const apply = safeHref(job.applyUrl);
  const Heading = headingLevel === 1 ? 'h1' : 'h2';
  // Section headings sit one level below the job title.
  const Sub = headingLevel === 1 ? 'h2' : 'h3';
  const act = (kind: ActionKind) => {
    onAction?.(kind);
    void actions.run(item.jobId, kind, kind === 'passCompany' ? (sameCompany?.() ?? []) : []);
  };
  return (
    <div className="job-view">
      <Heading className="job-view-title">{item.title}</Heading>
      {item.takenDownAt && (
        <p className="notice notice-taken-down">
          This posting has been taken down (checked {checkedText(item.takenDownAt)})
        </p>
      )}
      <p className="job-meta">
        Score {item.score} | {place}
      </p>
      {item.pay && <p className="job-pay">{item.pay}</p>}
      {item.ageDays != null && <p className="job-meta">{ageText(item.ageDays)}</p>}
      {item.closed && <p className="job-closed">closed since you saw it</p>}
      <Tags stackHits={item.stackHits} flags={item.flags} />
      {actions.error && (
        <p role="alert" className="error">
          {actions.error}
        </p>
      )}
      <p className="job-state">{stateLabels[job.state]}</p>
      <div className="job-actions">
        {job.state === 'NEW' && (
          <>
            <button type="button" disabled={busy} onClick={() => act('interested')}>
              Interested
            </button>
            <button type="button" className="secondary" disabled={busy} onClick={() => act('pass')}>
              Pass
            </button>
            <button
              type="button"
              className="secondary"
              disabled={busy}
              onClick={() => act('passCompany')}
            >
              Pass, never show this company
            </button>
          </>
        )}
        {job.state === 'INTERESTED' && (
          <button type="button" className="secondary" disabled={busy} onClick={() => act('notForMe')}>
            Not for me
          </button>
        )}
        {job.state === 'PASSED' && (
          <button type="button" disabled={busy} onClick={() => act('interested')}>
            Interested
          </button>
        )}
        {job.state === 'APPLIED' && job.applicationId != null && (
          <Link className="button" to={`/applications/${job.applicationId}`}>
            Open the application
          </Link>
        )}
      </div>
      <div className="job-actions">
        {posting && (
          <a className="button" href={posting} target="_blank" rel="noopener noreferrer">
            Open the posting
          </a>
        )}
        {apply && (
          <a className="button secondary" href={apply} target="_blank" rel="noopener noreferrer">
            Open the apply page
          </a>
        )}
      </div>
      {job.reasons.length > 0 && (
        <section>
          <Sub>Why this score</Sub>
          <ul className="reasons">
            {job.reasons.map((r, i) => (
              // The server's reason text already ends with its points, as in "stack hits 2 (+24)".
              <li key={i}>{r.text}</li>
            ))}
          </ul>
        </section>
      )}
      {job.facts.length > 0 && (
        <section>
          <Sub>Facts</Sub>
          <dl className="facts">
            {job.facts.map((f, i) => (
              <div key={i}>
                <dt>{f.label}</dt>
                <dd>{f.value}</dd>
              </div>
            ))}
          </dl>
        </section>
      )}
      <section>
        <Sub>Posting</Sub>
        {/* The server sanitizes this field (allow-list, no attributes); it is the only HTML rendered. */}
        <div className="posting" dangerouslySetInnerHTML={{ __html: job.descriptionHtml }} />
      </section>
    </div>
  );
}
