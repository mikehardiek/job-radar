import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import type { ApolloClient } from '@apollo/client';
import { createClient } from './apollo';
import { LastGoodRunQuery } from './useRefreshOnReturn';
import Inbox from './pages/Inbox';
import Shortlist from './pages/Shortlist';
import Applications from './pages/Applications';
import Application from './pages/Application';
import { mockFetch, operationOf, type Call } from './test/fetchMock';
import { detail, summary } from './test/applicationFixtures';
import { stubWide } from './test/matchMedia';
import { job as jobDetail } from './test/jobFixtures';

function job(jobId: number, title: string) {
  return {
    __typename: 'InboxItem',
    jobId,
    score: 60,
    title,
    company: 'Adventure Test Works',
    location: null,
    pay: null,
    ageDays: null,
    stackHits: [],
    flags: [],
    isNew: false,
    closed: false,
  };
}

const pages: [string, string, () => React.ReactElement, string, (c: Call) => unknown][] = [
  [
    'Inbox',
    'Inbox',
    () => <Inbox />,
    '/',
    () => ({
      inbox: {
        __typename: 'InboxConnection',
        pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
        nodes: [job(1, 'Platform Engineer')],
      },
    }),
  ],
  ['Shortlist', 'Shortlist', () => <Shortlist />, '/shortlist', () => ({ shortlist: [job(3, 'Open Role')] })],
  [
    'Applications',
    'ApplicationsList',
    () => <Applications />,
    '/applications',
    () => ({ applications: { __typename: 'ApplicationSections', inMotion: [], pending: [summary()], concluded: [] } }),
  ],
  ['Application', 'ApplicationPage', () => <Application />, '/applications/9', () => ({ application: detail() })],
];

function renderAt(client: ApolloClient, path: string, element: React.ReactElement) {
  return render(
    <ApolloProvider client={client}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path={path === '/applications/9' ? '/applications/:id' : path} element={element} />
        </Routes>
      </MemoryRouter>
    </ApolloProvider>,
  );
}

/** What the header's query leaves in the cache when it reads the last good run. */
function headerSees(client: ApolloClient, id: number) {
  act(() => {
    client.writeQuery({
      query: LastGoodRunQuery,
      // With __typename, as the server sends it, so the cache normalizes it like the header's result.
      data: { lastRun: { __typename: 'LastRuns', latestSucceeded: { __typename: 'RunInfo', id } } } as never,
    });
  });
}

describe('Pages refresh in an open tab', () => {
  beforeEach(() => window.sessionStorage.clear());
  afterEach(() => vi.unstubAllGlobals());

  it.each(pages)('%s_refetches_on_focus_visibility_and_a_new_good_run', async (_name, op, element, path, data) => {
    const { calls } = mockFetch((c) => (operationOf(c) === op ? { status: 200, json: { data: data(c) } } : undefined));
    const client = createClient();
    renderAt(client, path, element());
    const count = () => calls.filter((c) => operationOf(c) === op).length;
    await waitFor(() => expect(count()).toBe(1));

    window.dispatchEvent(new Event('focus'));
    await waitFor(() => expect(count()).toBe(2));
    document.dispatchEvent(new Event('visibilitychange'));
    await waitFor(() => expect(count()).toBe(3));

    // The header learns of the last good run (first sight: no refetch), then of a newer one (overnight, or a run Claude started).
    headerSees(client, 8);
    await new Promise((r) => setTimeout(r, 50));
    expect(count()).toBe(3);
    headerSees(client, 9);
    await waitFor(() => expect(count()).toBe(4));
  });

  it('Wide_Inbox_keeps_its_list_on_focus_but_reloads_it_after_a_new_good_run', async () => {
    stubWide(true);
    const { calls } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Inbox')
        return { status: 200, json: { data: pages[0][4](c) } };
      if (op === 'InboxCount') return { status: 200, json: { data: { total: 1, matching: 1 } } };
      if (op === 'JobDetail') return { status: 200, json: { data: { job: jobDetail('NEW', null, null, { jobId: 1, title: 'Platform Engineer' }) } } };
      return undefined;
    });
    const client = createClient();
    renderAt(client, '/', <Inbox />);
    const count = () => calls.filter((c) => operationOf(c) === 'Inbox').length;
    await waitFor(() => expect(count()).toBe(1));
    window.dispatchEvent(new Event('focus'));
    await new Promise((r) => setTimeout(r, 50));
    expect(count()).toBe(1);
    headerSees(client, 8);
    await new Promise((r) => setTimeout(r, 50));
    headerSees(client, 9);
    await waitFor(() => expect(count()).toBe(2));
  });

  it('A_row_hidden_by_an_action_stays_hidden_when_a_refetch_still_returns_it', async () => {
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Shortlist') return { status: 200, json: { data: { shortlist: [job(3, 'Open Role'), job(4, 'Other Role')] } } };
      if (op === 'NotForMe') return { status: 200, json: { data: { notForMe: { __typename: 'MarkResult', undoToken: 't' } } } };
      return undefined;
    });
    const user = userEvent.setup();
    renderAt(createClient(), '/shortlist', <Shortlist />);
    const row = (await screen.findByText('Open Role')).closest('li')!;
    await user.click(within(row).getByRole('button', { name: 'Not for me' }));
    await waitFor(() => expect(screen.queryByText('Open Role')).toBeNull());

    window.dispatchEvent(new Event('focus'));
    await new Promise((r) => setTimeout(r, 50));
    expect(screen.queryByText('Open Role')).toBeNull();
    expect(screen.getByText('Other Role')).toBeInTheDocument();
  });

  it('Details_follow_a_refetch', async () => {
    let state = detail({}, { nextStep: 'Call' });
    mockFetch((c) => (operationOf(c) === 'ApplicationPage' ? { status: 200, json: { data: { application: state } } } : undefined));
    renderAt(createClient(), '/applications/9', <Application />);
    expect(await screen.findByRole('region', { name: 'Details' })).toHaveTextContent('Call');
    // Claude's connector changed it while the tab was in the background.
    state = detail({}, { nextStep: 'Changed through Claude' });
    window.dispatchEvent(new Event('focus'));
    await waitFor(() => expect(screen.getByRole('region', { name: 'Details' })).toHaveTextContent('Changed through Claude'));
  });
});
