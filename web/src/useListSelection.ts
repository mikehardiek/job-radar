import { useCallback, useEffect, useRef, useState } from 'react';
import { useSearchParams } from 'react-router';
import { useJobActions } from './useJobActions';
import type { ActionKind } from './useJobActions';
import { nextSelection } from './inboxSelection';

export interface ListRow {
  jobId: number;
  company: string;
}

function sameName(a: string, b: string): boolean {
  return a.trim().toLowerCase() === b.trim().toLowerCase();
}

interface Options<T extends ListRow> {
  /** The PC split layout (useWide). */
  wide: boolean;
  /** Every loaded row, in list order. */
  items: T[];
  /** The list is loaded and not loading. */
  ready: boolean;
  hasNextPage?: boolean;
  /** Loads the next page; resolves to its first job, or null. */
  loadMore?: () => Promise<number | null>;
  /** Extra work after an action or undo goes through (the Inbox reads its count again). */
  onChanged?: () => unknown;
  /** Whether an action takes the job off this list (default: every action). A job that stays is not jumped from. */
  leaves?: (kind: ActionKind) => boolean;
}

/**
 * The sorting actions of a job list plus, in the PC split layout, the job open beside it: the selection lives in
 * `?job=`, the first job opens on landing, and a decision on a listed job jumps to the next one (see nextSelection).
 */
export function useListSelection<T extends ListRow>({
  wide,
  items,
  ready,
  hasNextPage = false,
  loadMore,
  onChanged,
  leaves = () => true,
}: Options<T>) {
  const [params, setParams] = useSearchParams();
  const jobParam = params.get('job');
  /** The job open in the pane (PC layout only); NaN for an address that names no job. */
  const selected = wide && jobParam != null ? Number(jobParam) : null;
  const [reloadKey, setReloadKey] = useState(0);
  // Set by a filter change: once the new list is in, a selection that is not in it moves to the first job.
  const filterChanged = useRef(false);
  // Set when the pane acts on a job that is not a row: once the action is through, the pane reloads that job.
  const reloadAfter = useRef(false);
  const actions = useJobActions({
    onChanged: () => {
      if (reloadAfter.current) {
        reloadAfter.current = false;
        setReloadKey((k) => k + 1);
      }
      return onChanged?.();
    },
    hides: leaves,
  });
  const visible = items.filter((n) => !actions.hidden.has(n.jobId));

  const select = useCallback(
    (jobId: number | null, replace: boolean) =>
      setParams(
        (prev) => {
          const next = new URLSearchParams(prev);
          if (jobId == null) next.delete('job');
          else next.set('job', String(jobId));
          return next;
        },
        { replace },
      ),
    [setParams],
  );
  const firstVisible = visible[0]?.jobId ?? null;
  // Every job the last jump treated as gone. While that action is still in flight, rows it will hide (the rest of a
  // passed company) are still listed; the auto-select must not open one of them.
  const jumpGone = useRef<ReadonlySet<number>>(new Set());
  const autoFirst =
    visible.find((n) => !(actions.pending.size > 0 && jumpGone.current.has(n.jobId)))?.jobId ?? null;
  const selectedListed = selected != null && visible.some((n) => n.jobId === selected);
  useEffect(() => {
    if (!wide || !ready) return;
    if (filterChanged.current) {
      filterChanged.current = false;
      if (jobParam != null && selectedListed) return;
      select(firstVisible, true);
      return;
    }
    // Landing on the list with nothing selected: the first job opens.
    if (jobParam == null && autoFirst != null) select(autoFirst, true);
  }, [wide, ready, jobParam, selectedListed, firstVisible, autoFirst, select]);

  const sameCompany = (jobId: number) => {
    const row = items.find((n) => n.jobId === jobId);
    return row ? items.filter((o) => sameName(o.company, row.company)).map((o) => o.jobId) : [];
  };
  /** After a decision on a listed job, the selection moves on; past the last loaded row, the next page loads. */
  const jump = (jobId: number, kind: ActionKind) => {
    const gone = new Set(actions.hidden);
    gone.add(jobId);
    if (kind === 'passCompany') for (const id of sameCompany(jobId)) gone.add(id);
    jumpGone.current = gone;
    const next = nextSelection(
      items.map((n) => n.jobId),
      gone,
      jobId,
    );
    if (next == null && hasNextPage && loadMore) {
      void loadMore().then((first) => select(first, true));
      return;
    }
    select(next, true);
  };
  const onPaneAction = (jobId: number, kind: ActionKind) => {
    if (leaves(kind) && visible.some((n) => n.jobId === jobId)) jump(jobId, kind);
    else reloadAfter.current = true;
  };

  return {
    actions,
    visible,
    selected,
    select,
    sameCompany,
    jump,
    onPaneAction,
    reloadKey,
    reloadPane: () => setReloadKey((k) => k + 1),
    markFilterChanged: () => {
      filterChanged.current = true;
    },
  };
}
