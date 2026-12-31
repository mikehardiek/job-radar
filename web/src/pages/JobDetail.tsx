import { Link, useParams } from 'react-router';
import { useQuery } from '@apollo/client/react';
import UndoToast from '../components/UndoToast';
import JobView, { JobQuery } from '../components/JobView';
import { useJobActions } from '../useJobActions';

export default function JobDetail() {
  const { id } = useParams();
  const jobId = Number(id);
  const valid = Number.isSafeInteger(jobId) && jobId > 0;
  const { data, loading, error, refetch } = useQuery(JobQuery, {
    variables: { id: jobId },
    skip: !valid,
    fetchPolicy: 'network-only',
  });
  // After an action or its undo the page reloads the job, so it shows where the job now stands.
  const actions = useJobActions({ onChanged: () => refetch() });
  const job = data?.job;

  if (!valid || (data && !job)) {
    return (
      <main className="page page-narrow">
        <p>That job was not found.</p>
        <Link to="/">Back to the inbox</Link>
      </main>
    );
  }
  if (error) {
    return (
      <main className="page page-narrow">
        <p role="alert" className="error">
          Could not load this job. Try again.
        </p>
      </main>
    );
  }
  if (!job) {
    return (
      <main className="page page-narrow">
        <p>{loading ? 'Loading' : ''}</p>
      </main>
    );
  }

  return (
    <main className="page page-narrow job-detail">
      <p>
        <Link to="/">Back to the inbox</Link>
      </p>
      <JobView job={job} actions={actions} />
      {actions.toast && (
        <UndoToast text={actions.toast} onUndo={actions.undo} undoing={actions.undoing} onDismiss={actions.dismiss} />
      )}
    </main>
  );
}
