import { useState } from 'react';
import { useQuery } from '@apollo/client/react';
import { graphql } from '../gql';
import Filters, { noFilters } from '../components/Filters';
import type { FilterState } from '../components/Filters';
import InboxRow from '../components/InboxRow';
import JobPane from '../components/JobPane';
import { useWide } from '../useWide';
import { useListSelection } from '../useListSelection';
import UndoToast from '../components/UndoToast';
import { useRefreshOnReturn } from '../useRefreshOnReturn';

const InboxQuery = graphql(`
  query Inbox($filter: InboxFilterInput, $after: String) {
    inbox(filter: $filter, first: 25, after: $after) {
      pageInfo {
        hasNextPage
        endCursor
      }
      nodes {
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
      }
    }
  }
`);

const InboxCountQuery = graphql(`
  query InboxCount($filter: InboxFilterInput) {
    total: inboxCount
    matching: inboxCount(filter: $filter)
  }
`);

function jobs(n: number): string {
  return `${n.toLocaleString()} ${n === 1 ? 'job' : 'jobs'}`;
}


function toInput(f: FilterState) {
  return {
    newOnly: f.newOnly || null,
    hasPay: f.hasPay || null,
    stackHit: f.stackHit || null,
    employerType: f.employerType,
    flags: f.flags.length ? f.flags : null,
  };
}

export default function Inbox() {
  const [filters, setFiltersState] = useState<FilterState>(noFilters);
  const wide = useWide();
  const input = toInput(filters);
  const filtered = Object.values(input).some((v) => v != null);
  const count = useQuery(InboxCountQuery, { variables: { filter: input }, fetchPolicy: 'network-only' });
  const { data, loading, error, fetchMore, refetch } = useQuery(InboxQuery, {
    variables: { filter: input },
    fetchPolicy: 'network-only',
  });
  const counts = count.data;
  const [loadingMore, setLoadingMore] = useState(false);

  const items = (data?.inbox?.nodes ?? []).filter((n) => n != null);
  const flagOptions = [...new Set(items.flatMap((n) => n.flags))];
  const page = data?.inbox?.pageInfo;
  // A sorted job leaves the inbox (and an undo brings it back): the count is read again.
  const { actions, visible, selected, select, sameCompany, jump, onPaneAction, reloadKey, reloadPane, markFilterChanged } =
    useListSelection({
      wide,
      items,
      ready: !!data && !loading,
      hasNextPage: page?.hasNextPage ?? false,
      loadMore: () => more(),
      onChanged: () => count.refetch(),
    });
  const setFilters = (f: FilterState) => {
    markFilterChanged();
    setFiltersState(f);
  };
  // Phone: back to the first page of the current filters (what was sorted is gone, new jobs are on top).
  // PC split view, coming back to the window: the loaded pages, scroll and selection stay; only the count and the open
  // job are read again, so returning from the posting's tab does not lose the place. A new good run still reloads.
  useRefreshOnReturn((reason) => {
    if (wide && reason === 'return') {
      reloadPane();
      return count.refetch();
    }
    return Promise.all([refetch(), count.refetch()]);
  });

  /** Loads the next page; resolves to the first job on it, or null. */
  async function more(): Promise<number | null> {
    if (!page?.endCursor) return null;
    setLoadingMore(true);
    try {
      const result = await fetchMore({
        variables: { after: page.endCursor },
        updateQuery: (prev, { fetchMoreResult }) => {
          if (!prev.inbox || !fetchMoreResult.inbox) return prev;
          return {
            inbox: {
              ...fetchMoreResult.inbox,
              nodes: [...(prev.inbox.nodes ?? []), ...(fetchMoreResult.inbox.nodes ?? [])],
            },
          };
        },
      });
      return result.data?.inbox?.nodes?.find((n) => n != null)?.jobId ?? null;
    } catch {
      // The button stays; tapping it again retries.
      return null;
    } finally {
      setLoadingMore(false);
    }
  }

  const listColumn = (
    <>
      <h1>Inbox</h1>
      {counts && (
        <p className="muted inbox-count" aria-live="polite">
          {filtered ? `${counts.matching.toLocaleString()} of ${jobs(counts.total)} match these filters` : jobs(counts.total)}
        </p>
      )}
      <Filters value={filters} onChange={setFilters} flagOptions={flagOptions} />
      {actions.error && (
        <p role="alert" className="error">
          {actions.error}
        </p>
      )}
      {error && (
        <p role="alert" className="error">
          Could not load the inbox. Try again.
        </p>
      )}
      {loading && !data && <p>Loading</p>}
      {/* Only when no more pages exist: sorting the loaded rows does not mean nothing is left. */}
      {data && visible.length === 0 && !page?.hasNextPage && <p className="empty">Nothing new to sort.</p>}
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
                if (wide && item.jobId === selected) jump(item.jobId, 'pass');
                void actions.run(item.jobId, 'pass');
              }}
            >
              Pass
            </button>
          </InboxRow>
        ))}
      </ul>
      {page?.hasNextPage && (
        <button type="button" className="secondary" disabled={loadingMore} onClick={() => void more()}>
          Load more
        </button>
      )}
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
