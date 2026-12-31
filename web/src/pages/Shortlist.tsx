import { useQuery } from '@apollo/client/react';
import { graphql } from '../gql';
import InboxRow from '../components/InboxRow';
import JobPane from '../components/JobPane';
import UndoToast from '../components/UndoToast';
import { useListSelection } from '../useListSelection';
import { useRefreshOnReturn } from '../useRefreshOnReturn';
import { useWide } from '../useWide';

const ShortlistQuery = graphql(`
  query Shortlist {
    shortlist {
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
  }
`);

function jobs(n: number): string {
  return `${n.toLocaleString()} ${n === 1 ? 'job' : 'jobs'}`;
}

export default function Shortlist() {
  const wide = useWide();
  const { data, loading, error, refetch } = useQuery(ShortlistQuery, { fetchPolicy: 'network-only' });
  const items = data?.shortlist ?? [];
  const { actions, visible, selected, select, sameCompany, jump, onPaneAction, reloadKey, reloadPane } = useListSelection({
    wide,
    items,
    ready: !!data && !loading,
    // Interested keeps (or puts) a job on the Shortlist; the list is read again so a newly shortlisted job shows up.
    leaves: (kind) => kind !== 'interested',
    onChanged: () => refetch(),
  });
  // PC split view, coming back to the window: the list and selection stay and only the open job is read again.
  // Otherwise (the phone, or a new good run) the list reloads.
  useRefreshOnReturn((reason) => {
    if (wide && reason === 'return') {
      reloadPane();
      return Promise.resolve();
    }
    return refetch();
  });

  const listColumn = (
    <>
      <h1>Shortlist</h1>
      {data && (
        <p className="muted inbox-count" aria-live="polite">
          {jobs(visible.length)}
        </p>
      )}
      {actions.error && (
        <p role="alert" className="error">
          {actions.error}
        </p>
      )}
      {error && (
        <p role="alert" className="error">
          Could not load the shortlist. Try again.
        </p>
      )}
      {loading && !data && <p>Loading</p>}
      {data && visible.length === 0 && <p className="empty">The shortlist is empty.</p>}
      <ul className="inbox-list">
        {visible.map((item) => (
          <InboxRow
            key={item.jobId}
            item={item}
            selected={wide && item.jobId === selected}
            onSelect={wide ? (id) => select(id, false) : undefined}
          >
            <button
              type="button"
              className="secondary"
              disabled={actions.pending.has(item.jobId)}
              onClick={() => {
                if (wide && item.jobId === selected) jump(item.jobId, 'notForMe');
                void actions.run(item.jobId, 'notForMe');
              }}
            >
              Not for me
            </button>
          </InboxRow>
        ))}
      </ul>
    </>
  );

  return (
    <main className={wide ? 'page inbox-page' : 'page page-narrow'}>
      {wide ? (
        <div className="inbox-split">
          <div className="inbox-list-col">{listColumn}</div>
          <JobPane
            jobId={selected}
            actions={actions}
            sameCompany={sameCompany}
            onAction={onPaneAction}
            reloadKey={reloadKey}
            emptyText="The shortlist is empty."
          />
        </div>
      ) : (
        listColumn
      )}
      {actions.toast && (
        <UndoToast text={actions.toast} onUndo={actions.undo} undoing={actions.undoing} onDismiss={actions.dismiss} />
      )}
    </main>
  );
}
