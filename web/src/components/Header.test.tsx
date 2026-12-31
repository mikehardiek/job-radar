import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import Header from './Header';
import { mockFetch, operationOf } from '../test/fetchMock';

interface RunRow {
  id: number;
  state: string;
  startedAt: string;
  finishedAt: string | null;
}
const goodRun: RunRow = { id: 8, state: 'succeeded', startedAt: '2026-12-01T02:00:00Z', finishedAt: '2026-12-01T02:30:00Z' };
const recentBackup = { at: '2026-12-01T10:31:00Z', name: '2026-12-01' };

function lastRunData(
  good: boolean,
  { latest = null, backup = recentBackup }: { latest?: RunRow | null; backup?: typeof recentBackup | null } = {},
) {
  const run = (r: RunRow | null) => (r ? { __typename: 'RunInfo', ...r } : null);
  return {
    data: {
      lastRun: {
        __typename: 'LastRuns',
        latest: run(latest),
        latestSucceeded: run(good ? goodRun : null),
      },
      lastBackup: backup ? { __typename: 'BackupInfo', ...backup } : null,
    },
  };
}

function LoginProbe() {
  const { search } = useLocation();
  return <p>{`Login page${search}`}</p>;
}

function renderHeader(client = createClient()) {
  return render(
    <ApolloProvider client={client}>
      <MemoryRouter initialEntries={['/shortlist']}>
        <Routes>
          <Route path="/login" element={<LoginProbe />} />
          <Route path="*" element={<Header />} />
        </Routes>
      </MemoryRouter>
    </ApolloProvider>,
  );
}

describe('Header', () => {
  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    // A day after the good run and the backup above: neither is stale.
    vi.setSystemTime(new Date('2026-12-02T08:00:00Z'));
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('Header_shows_the_brand_last_run_and_backup_and_no_run_now', async () => {
    const { calls } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true) };
      return undefined;
    });
    renderHeader();
    expect(screen.getByText('Job Radar')).toHaveClass('brand-name');
    expect(await screen.findByText(/Last good run:/)).toHaveTextContent('2026');
    expect(screen.getByText(/^Last backup: /)).toHaveTextContent(new Date(recentBackup.at).toLocaleDateString());
    expect(screen.queryByRole('button', { name: /run now/i })).toBeNull();
    expect(screen.getByRole('button', { name: 'Sign out' })).toBeInTheDocument();
    // The header only reads: no run status query and no run request.
    expect(calls.map((c) => operationOf(c))).toEqual(['HeaderLastRun']);
  });

  it('Header_without_a_good_run_says_so', async () => {
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(false) };
      return undefined;
    });
    renderHeader();
    expect(await screen.findByText('Last good run: none yet')).toBeInTheDocument();
  });

  it('Header_shows_a_failed_latest_run_with_its_time', async () => {
    const failed: RunRow = { id: 9, state: 'failed', startedAt: '2026-12-02T02:00:00Z', finishedAt: '2026-12-02T02:05:00Z' };
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true, { latest: failed }) };
      return undefined;
    });
    renderHeader();
    const shown = await screen.findByText(/Last run failed/);
    expect(shown).toHaveTextContent(new Date('2026-12-02T02:05:00Z').toLocaleString());
    expect(shown).toHaveClass('warning');
    expect(screen.getByText(/Last good run:/)).not.toHaveClass('warning');
  });

  it('Header_does_not_flag_a_latest_run_that_succeeded_or_found_nothing_new', async () => {
    for (const state of ['succeeded', 'no_new_snapshot', 'already_processed', 'running']) {
      const latest: RunRow = { id: 9, state, startedAt: '2026-12-02T02:00:00Z', finishedAt: '2026-12-02T02:05:00Z' };
      mockFetch((c) => {
        const op = operationOf(c);
        if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true, { latest }) };
        return undefined;
      });
      const { unmount } = renderHeader();
      await screen.findByText(/Last good run: .*2026/);
      expect(screen.queryByText(/Last run /)).toBeNull();
      unmount();
    }
  });

  it('Header_warns_when_the_last_good_run_is_older_than_36_hours_or_missing', async () => {
    vi.setSystemTime(new Date('2026-12-02T14:31:00Z')); // 36 h 1 min after the good run finished
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true) };
      return undefined;
    });
    const { unmount } = renderHeader();
    expect(await screen.findByText(/Last good run: .*2026/)).toHaveClass('warning');
    unmount();

    vi.setSystemTime(new Date('2026-12-02T14:29:00Z'));
    renderHeader();
    expect(await screen.findByText(/Last good run: .*2026/)).not.toHaveClass('warning');
  });

  it('Header_without_a_good_run_warns', async () => {
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(false) };
      return undefined;
    });
    renderHeader();
    expect(await screen.findByText('Last good run: none yet')).toHaveClass('warning');
  });

  it('Header_shows_the_last_backup_and_warns_when_missing_or_older_than_2_days', async () => {
    let backup: typeof recentBackup | null = recentBackup;
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true, { backup }) };
      return undefined;
    });
    let view = renderHeader();
    const fresh = await screen.findByText(/^Last backup: /);
    expect(fresh).toHaveTextContent(`Last backup: ${new Date(recentBackup.at).toLocaleDateString()}`);
    expect(fresh).not.toHaveClass('warning');
    view.unmount();

    vi.setSystemTime(new Date('2026-12-03T10:32:00Z')); // 2 days and a minute after the backup
    view = renderHeader();
    expect(await screen.findByText(/^Last backup: /)).toHaveClass('warning');
    view.unmount();

    backup = null;
    renderHeader();
    expect(await screen.findByText('Last backup: none yet')).toHaveClass('warning');
  });

  it('Header_refetches_on_focus_visibility_and_every_five_minutes', async () => {
    let latest: RunRow | null = null;
    const { calls } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true, { latest }) };
      return undefined;
    });
    renderHeader();
    await screen.findByText(/Last good run: .*2026/);
    const count = () => calls.filter((c) => operationOf(c) === 'HeaderLastRun').length;
    expect(count()).toBe(1);

    latest = { id: 10, state: 'failed', startedAt: '2026-12-02T07:00:00Z', finishedAt: '2026-12-02T07:01:00Z' };
    window.dispatchEvent(new Event('focus'));
    expect(await screen.findByText(/Last run failed/)).toBeInTheDocument();
    expect(count()).toBe(2);

    document.dispatchEvent(new Event('visibilitychange'));
    await vi.waitFor(() => expect(count()).toBe(3));

    await vi.advanceTimersByTimeAsync(5 * 60_000);
    await vi.waitFor(() => expect(count()).toBe(4));
  });

  it('Sign_out_network_failure_clears_store_and_leaves_with_signout_failed', async () => {
    const { fn } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true) };
      return undefined;
    });
    const client = createClient();
    const clear = vi.spyOn(client, 'clearStore');
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    renderHeader(client);
    await screen.findByText(/Last good run: .*2026/);
    fn.mockImplementation(async (input: RequestInfo | URL) => {
      if (String(input) === '/api/auth/logout') throw new TypeError('network down');
      throw new Error('unexpected');
    });
    await user.click(screen.getByRole('button', { name: 'Sign out' }));
    expect(await screen.findByText('Login page?signout=failed')).toBeInTheDocument();
    expect(clear).toHaveBeenCalled();
  });

  it('Sign_out_server_error_leaves_with_signout_failed', async () => {
    const { fn } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true) };
      return undefined;
    });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    renderHeader();
    await screen.findByText(/Last good run: .*2026/);
    fn.mockImplementation(async () => new Response('{}', { status: 500 }));
    await user.click(screen.getByRole('button', { name: 'Sign out' }));
    expect(await screen.findByText('Login page?signout=failed')).toBeInTheDocument();
  });

  it('Sign_out_when_already_signed_out_goes_to_login', async () => {
    const { fn } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'HeaderLastRun') return { status: 200, json: lastRunData(true) };
      return undefined;
    });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    renderHeader();
    await screen.findByText(/Last good run: .*2026/);
    fn.mockImplementation(async () => new Response('{}', { status: 401 }));
    await user.click(screen.getByRole('button', { name: 'Sign out' }));
    expect(await screen.findByText('Login page')).toBeInTheDocument();
  });
});
