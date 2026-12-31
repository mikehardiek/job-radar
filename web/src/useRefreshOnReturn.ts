import { useEffect, useRef } from 'react';
import { useQuery } from '@apollo/client/react';
import { graphql } from './gql';

/** The last good run as the header's query leaves it in the cache (read only from the cache, never fetched here). */
export const LastGoodRunQuery = graphql(`
  query RefreshLastGoodRun {
    lastRun {
      latestSucceeded {
        id
      }
    }
  }
`);

/**
 * Refetches a page's data when the tab comes back into view (window focus, or visibilitychange to visible) and when the
 * header sees a newer last good run (overnight, or after a run Claude started). A tab left open on the phone or the PC
 * then shows today's jobs and what the other device or Claude changed. Rows an action hid stay hidden (the pages filter
 * them), so a refetch never brings them back.
 */
export type RefreshReason = 'return' | 'newRun';

/** `reason` says why: the tab came back into view ('return'), or a newer good run brought new data ('newRun'). */
export function useRefreshOnReturn(refetch: (reason: RefreshReason) => Promise<unknown>): void {
  const latest = useRef(refetch);
  latest.current = refetch;

  useEffect(() => {
    const refresh = () => {
      if (document.visibilityState === 'hidden') return;
      void latest.current('return').catch(() => undefined);
    };
    window.addEventListener('focus', refresh);
    document.addEventListener('visibilitychange', refresh);
    return () => {
      window.removeEventListener('focus', refresh);
      document.removeEventListener('visibilitychange', refresh);
    };
  }, []);

  const { data } = useQuery(LastGoodRunQuery, { fetchPolicy: 'cache-only' });
  const runId = data?.lastRun?.latestSucceeded?.id;
  const seen = useRef<number | undefined>(undefined);
  useEffect(() => {
    if (runId == null) return;
    // The first value is the run the page was loaded after; only a newer one means new data.
    if (seen.current !== undefined && seen.current !== runId) void latest.current('newRun').catch(() => undefined);
    seen.current = runId;
  }, [runId]);
}
