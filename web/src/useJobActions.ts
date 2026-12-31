import { useCallback, useRef, useState } from 'react';
import { useApolloClient } from '@apollo/client/react';
import { graphql } from './gql';

const MarkInterested = graphql(`
  mutation MarkInterested($jobId: Long!) {
    markInterested(jobId: $jobId) {
      undoToken
    }
  }
`);
const PassJob = graphql(`
  mutation PassJob($jobId: Long!, $excludeCompany: Boolean!) {
    pass(jobId: $jobId, excludeCompany: $excludeCompany) {
      undoToken
    }
  }
`);
const NotForMe = graphql(`
  mutation NotForMe($jobId: Long!) {
    notForMe(jobId: $jobId) {
      undoToken
    }
  }
`);
const UndoAction = graphql(`
  mutation UndoAction($jobId: Long!, $undoToken: String!) {
    undoAction(jobId: $jobId, undoToken: $undoToken) {
      undone
      decisionRemoved
    }
  }
`);

export type ActionKind = 'interested' | 'pass' | 'passCompany' | 'notForMe';

const done: Record<ActionKind, string> = {
  interested: 'Marked interested',
  pass: 'Passed',
  passCompany: 'Passed, and this company will not be shown again',
  notForMe: 'Moved out of the shortlist',
};

interface Last {
  jobId: number;
  kind: ActionKind;
  /** Every row hidden by this action, the job itself included. */
  ids: number[];
  /** The server's token for this action: undo reverts exactly what it wrote, and a repeated undo changes nothing. */
  undoToken: string;
}

/**
 * Sorting actions with an optimistic hide, a per-job in-flight guard (a second tap sends nothing)
 * and an undo for the last action.
 */
export function useJobActions(options: { onChanged?: () => unknown; hides?: (kind: ActionKind) => boolean } = {}) {
  const onChanged = useRef(options.onChanged);
  onChanged.current = options.onChanged;
  // Which actions take the job off the page's list (all by default; on the Shortlist, Interested keeps it).
  const hides = useRef(options.hides);
  hides.current = options.hides;
  const client = useApolloClient();
  const [hidden, setHidden] = useState<ReadonlySet<number>>(new Set());
  const [pending, setPending] = useState<ReadonlySet<number>>(new Set());
  const inFlight = useRef(new Set<number>());
  const [last, setLast] = useState<Last | null>(null);
  const [toast, setToast] = useState<string | null>(null);
  const [undoing, setUndoing] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const setBusy = (jobId: number, on: boolean) => {
    if (on) inFlight.current.add(jobId);
    else inFlight.current.delete(jobId);
    setPending(new Set(inFlight.current));
  };
  const setGone = (jobId: number, gone: boolean) =>
    setHidden((prev) => {
      const next = new Set(prev);
      if (gone) next.add(jobId);
      else next.delete(jobId);
      return next;
    });

  const run = useCallback(
    async (jobId: number, kind: ActionKind, sameCompany: number[] = []) => {
      if (inFlight.current.has(jobId)) return;
      setBusy(jobId, true);
      setError(null);
      const hide = hides.current?.(kind) ?? true;
      if (hide) setGone(jobId, true);
      try {
        let undoToken: string | null | undefined;
        if (kind === 'interested') {
          const result = await client.mutate({ mutation: MarkInterested, variables: { jobId } });
          if (result.error) throw result.error;
          undoToken = result.data?.markInterested.undoToken;
        } else if (kind === 'notForMe') {
          const result = await client.mutate({ mutation: NotForMe, variables: { jobId } });
          if (result.error) throw result.error;
          undoToken = result.data?.notForMe.undoToken;
        } else {
          const result = await client.mutate({ mutation: PassJob, variables: { jobId, excludeCompany: kind === 'passCompany' } });
          if (result.error) throw result.error;
          undoToken = result.data?.pass.undoToken;
        }
        const ids = kind === 'passCompany' ? [...new Set([jobId, ...sameCompany])] : [jobId];
        if (hide) for (const id of ids) setGone(id, true);
        // No token: nothing changed on the server (for example already on the shortlist through a copy), so nothing to undo.
        setLast(undoToken ? { jobId, kind, ids, undoToken } : null);
        setToast(done[kind]);
        void Promise.resolve(onChanged.current?.()).catch(() => undefined);
      } catch {
        if (hide) setGone(jobId, false);
        setError('That did not go through. Try again.');
      } finally {
        setBusy(jobId, false);
      }
    },
    [client],
  );

  const undo = useCallback(async () => {
    if (!last || undoing) return;
    setUndoing(true);
    setError(null);
    try {
      const result = await client.mutate({ mutation: UndoAction, variables: { jobId: last.jobId, undoToken: last.undoToken } });
      if (result.error) throw result.error;
      const r = result.data?.undoAction;
      if (r?.undone) {
        for (const id of last.ids) setGone(id, false);
        setToast(
          last.kind === 'passCompany' && r.decisionRemoved
            ? 'Undone. This company can be shown again. Jobs a nightly run already removed for it come back on the next run.'
            : 'Undone.',
        );
      } else {
        setToast('There was nothing to undo.');
      }
      setLast(null);
      void Promise.resolve(onChanged.current?.()).catch(() => undefined);
    } catch {
      setError('Could not undo. Try again.');
    } finally {
      setUndoing(false);
    }
  }, [client, last, undoing]);

  return {
    hidden,
    pending,
    run,
    undo: last ? undo : undefined,
    undoing,
    toast,
    error,
    dismiss: () => {
      setToast(null);
      setLast(null);
    },
  };
}
