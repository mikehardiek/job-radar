import { useEffect } from 'react';
import { NavLink, useNavigate } from 'react-router';
import { useApolloClient, useQuery } from '@apollo/client/react';
import { graphql } from '../gql';
import { apiFetch } from '../apollo';

const LastRunQuery = graphql(`
  query HeaderLastRun {
    lastRun {
      latest { id state startedAt finishedAt }
      latestSucceeded { id state startedAt finishedAt }
    }
    lastBackup { at name }
  }
`);

/** The header's run and backup state is refetched this often, and whenever the tab comes back into view. */
const REFRESH_MS = 5 * 60_000;
const HOUR_MS = 3_600_000;
/** A last good run older than this is shown as a warning (a nightly run was missed or failed). */
const RUN_STALE_MS = 36 * HOUR_MS;
/** A last backup older than this is shown as a warning. */
const BACKUP_STALE_MS = 48 * HOUR_MS;
/** Latest-run states that are not a problem: a success, a run still going, or nothing new to process. */
const QUIET_STATES = new Set(['succeeded', 'running', 'no_new_snapshot', 'already_processed']);

function formatTime(iso: string): string {
  return new Date(iso).toLocaleString();
}

function olderThan(iso: string, ms: number): boolean {
  return Date.now() - new Date(iso).getTime() > ms;
}

/** The app header: navigation, the last run and backup (read only; Claude's connector starts a run), and sign out. */
export default function Header() {
  const navigate = useNavigate();
  const client = useApolloClient();
  const lastRun = useQuery(LastRunQuery, { pollInterval: REFRESH_MS });

  // A tab left open (a phone, overnight) must not keep showing yesterday's state.
  const refetchLastRun = lastRun.refetch;
  useEffect(() => {
    const refresh = () => {
      if (document.visibilityState === 'hidden') return;
      void refetchLastRun().catch(() => undefined);
    };
    window.addEventListener('focus', refresh);
    document.addEventListener('visibilitychange', refresh);
    return () => {
      window.removeEventListener('focus', refresh);
      document.removeEventListener('visibilitychange', refresh);
    };
  }, [refetchLastRun]);

  const good = lastRun.data?.lastRun.latestSucceeded;
  const latest = lastRun.data?.lastRun.latest;
  const backup = lastRun.data?.lastBackup;
  const goodAt = good ? (good.finishedAt ?? good.startedAt) : null;
  const goodStale = lastRun.data != null && (goodAt === null || olderThan(goodAt, RUN_STALE_MS));
  const latestProblem = latest && !QUIET_STATES.has(latest.state) ? latest : null;
  const backupStale = lastRun.data != null && (!backup || olderThan(backup.at, BACKUP_STALE_MS));

  async function signOut() {
    let ended = false;
    try {
      const response = await apiFetch('/api/auth/logout', { method: 'POST' }, { redirectOn401: false });
      ended = response.ok || response.status === 401;
    } catch {
      ended = false;
    }
    // Either way the tab must not keep cached data, and the signed-in screens are left.
    await client.clearStore().catch(() => undefined);
    navigate(ended ? '/login' : '/login?signout=failed');
  }

  return (
    <header className="app-header">
      <span className="brand">
        <span className="brand-mark" aria-hidden="true" />
        <span className="brand-name">Job Radar</span>
      </span>
      <nav className="app-nav" aria-label="Main">
        <NavLink to="/" end>
          Inbox
        </NavLink>
        <NavLink to="/shortlist">Shortlist</NavLink>
        <NavLink to="/applications">Applications</NavLink>
      </nav>
      <div className="app-run">
        {latestProblem && (
          <span className="run-problem warning">
            {`Last run ${latestProblem.state.replace(/_/g, ' ')} ${formatTime(latestProblem.finishedAt ?? latestProblem.startedAt)}`}
          </span>
        )}
        <span className={goodStale ? 'run-last warning' : 'run-last'}>
          {lastRun.data
            ? goodAt
              ? `Last good run: ${formatTime(goodAt)}`
              : 'Last good run: none yet'
            : 'Last good run: loading'}
        </span>
        {lastRun.data && (
          <span className={backupStale ? 'backup-last warning' : 'backup-last'}>
            {backup ? `Last backup: ${new Date(backup.at).toLocaleDateString()}` : 'Last backup: none yet'}
          </span>
        )}
        <span className="run-actions">
          <button type="button" className="link-button" onClick={() => void signOut()}>
            Sign out
          </button>
        </span>
      </div>
    </header>
  );
}
