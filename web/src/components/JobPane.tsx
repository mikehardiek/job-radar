import { useEffect, useRef } from 'react';
import { useQuery } from '@apollo/client/react';
import JobView, { JobQuery } from './JobView';
import type { JobActions } from './JobView';
import type { ActionKind } from '../useJobActions';

interface Props {
  /** The selected job; null when nothing is left to show. */
  jobId: number | null;
  /** The Inbox's actions, so a decision here hides the row and offers Undo like a row action. */
  actions: JobActions;
  /** Ids of the loaded rows of the same company as this job. */
  sameCompany: (jobId: number) => number[];
  /** Called as a sorting button is pressed, before the action is sent. */
  onAction: (jobId: number, kind: ActionKind) => void;
  /** Changing it reloads the shown job (after an action on a job that is not a row, or on return to the window). */
  reloadKey: number;
  /** Shown when no job is selected because the list is empty. */
  emptyText?: string;
}

/** The selected job beside the Inbox list (PC layout). */
export default function JobPane({ jobId, actions, sameCompany, onAction, reloadKey, emptyText = 'Nothing new to sort.' }: Props) {
  const valid = jobId != null && Number.isSafeInteger(jobId) && jobId > 0;
  const { data, loading, error, refetch } = useQuery(JobQuery, {
    variables: { id: jobId ?? 0 },
    skip: !valid,
    fetchPolicy: 'network-only',
  });
  const box = useRef<HTMLElement>(null);
  useEffect(() => {
    if (box.current) box.current.scrollTop = 0;
  }, [jobId]);
  const firstKey = useRef(reloadKey);
  useEffect(() => {
    if (reloadKey === firstKey.current || !valid) return;
    void refetch().catch(() => undefined);
  }, [reloadKey, valid, refetch]);

  let body;
  if (jobId == null) body = <p className="empty">{emptyText}</p>;
  else if (!valid || (data && !data.job)) body = <p>That job was not found.</p>;
  else if (error)
    body = (
      <p role="alert" className="error">
        Could not load this job. Try again.
      </p>
    );
  else if (!data?.job) body = <p>{loading ? 'Loading' : ''}</p>;
  else {
    const id = data.job.item.jobId;
    body = (
      <JobView
        job={data.job}
        actions={actions}
        headingLevel={2}
        sameCompany={() => sameCompany(id)}
        onAction={(kind) => onAction(id, kind)}
      />
    );
  }
  return (
    <section ref={box} className="inbox-pane" aria-label="Selected job">
      {body}
    </section>
  );
}
