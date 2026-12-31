import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import Shortlist from './Shortlist';
import { mockFetch, operationOf } from '../test/fetchMock';
import type { Call } from '../test/fetchMock';
import { item } from '../test/inboxFixtures';
import { job } from '../test/jobFixtures';
import { stubWide } from '../test/matchMedia';

const rows = [
  item({ jobId: 1, title: 'Platform Engineer', company: 'Northwind Test Co' }),
  item({ jobId: 2, title: 'Data Engineer', company: 'Contoso Test Ltd' }),
];

function handler(list: { jobId: number; title: string; company: string }[] = rows, byId: Record<number, unknown> = {}) {
  return (c: Call) => {
    const op = operationOf(c);
    if (op === 'Shortlist') return { status: 200, json: { data: { shortlist: list.map((r) => ({ ...r, takenDownAt: null })) } } };
    if (op === 'JobDetail') {
      const id = (c.body as { variables: { id: number } }).variables.id;
      if (id in byId) return { status: 200, json: { data: { job: byId[id] } } };
      const r = list.find((x) => x.jobId === id);
      return { status: 200, json: { data: { job: r ? job('INTERESTED', null, null, { jobId: id, title: r.title, company: r.company }) : null } } };
    }
    if (op === 'NotForMe') return { status: 200, json: { data: { notForMe: { __typename: 'MarkResult', undoToken: 'token-nfm' } } } };
    if (op === 'UndoAction')
      return { status: 200, json: { data: { undoAction: { __typename: 'UndoResult', undone: true, decisionRemoved: false } } } };
    return undefined;
  };
}

function renderShortlist(entries: string[] = ['/shortlist']) {
  return render(
    <ApolloProvider client={createClient()}>
      <MemoryRouter initialEntries={entries}>
        <Shortlist />
      </MemoryRouter>
    </ApolloProvider>,
  );
}

const pane = () => screen.getByRole('region', { name: 'Selected job' });
const paneTitle = async (title: string) =>
  expect(await within(pane()).findByRole('heading', { level: 2, name: title })).toBeInTheDocument();

describe('Shortlist split view', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Wide_selects_first_job_in_the_pane', async () => {
    stubWide(true);
    mockFetch(handler());
    renderShortlist();
    await paneTitle('Platform Engineer');
    expect(within(pane()).getByRole('button', { name: 'Not for me' })).toBeInTheDocument();
    expect(within(pane()).queryByRole('link', { name: 'I applied' })).toBeNull();
  });

  it('Wide_not_for_me_jumps_and_offers_undo', async () => {
    stubWide(true);
    mockFetch(handler());
    renderShortlist();
    await paneTitle('Platform Engineer');
    await userEvent.click(within(pane()).getByRole('button', { name: 'Not for me' }));
    await paneTitle('Data Engineer');
    expect(await screen.findByRole('status')).toHaveTextContent('Moved out of the shortlist');
    await userEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect(await screen.findByRole('link', { name: 'Platform Engineer' })).toBeInTheDocument();
    await paneTitle('Data Engineer');
  });

  it('Wide_not_for_me_on_last_job_empties_pane', async () => {
    stubWide(true);
    mockFetch(handler([rows[0]]));
    renderShortlist();
    await paneTitle('Platform Engineer');
    await userEvent.click(within(pane()).getByRole('button', { name: 'Not for me' }));
    expect(await within(pane()).findByText('The shortlist is empty.')).toBeInTheDocument();
  });

  it('Wide_refresh_on_return_keeps_the_list', async () => {
    stubWide(true);
    const { calls } = mockFetch(handler());
    renderShortlist();
    await paneTitle('Platform Engineer');
    const before = calls.length;
    act(() => {
      window.dispatchEvent(new Event('focus'));
    });
    await waitFor(() => expect(calls.slice(before).some((c) => operationOf(c) === 'JobDetail')).toBe(true));
    expect(calls.slice(before).some((c) => operationOf(c) === 'Shortlist')).toBe(false);
  });

  it('Job_param_not_on_shortlist_opens_in_pane', async () => {
    stubWide(true);
    mockFetch(handler(rows, { 50: job('APPLIED', 12, null, { jobId: 50, title: 'Applied Role' }) }));
    renderShortlist(['/shortlist?job=50']);
    await paneTitle('Applied Role');
    expect(within(pane()).getByRole('link', { name: 'Open the application' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Platform Engineer' })).toBeInTheDocument();
  });

  it('Narrow_has_no_pane', async () => {
    stubWide(false);
    mockFetch(handler());
    renderShortlist();
    expect(await screen.findByRole('link', { name: 'Platform Engineer' })).toHaveAttribute('href', '/jobs/1');
    expect(screen.queryByRole('region', { name: 'Selected job' })).toBeNull();
  });
});

describe('Shortlist review fixes', () => {
  afterEach(() => vi.unstubAllGlobals());
  const markOk = { status: 200, json: { data: { markInterested: { __typename: 'MarkResult', undoToken: 'token-mark' } } } };

  it('Interested_on_a_listed_passed_job_keeps_it_and_stays', async () => {
    stubWide(true);
    let state = 'PASSED';
    const base = handler(rows);
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'MarkInterested') {
        state = 'INTERESTED';
        return markOk;
      }
      if (op === 'JobDetail' && (c.body as { variables: { id: number } }).variables.id === 1)
        return { status: 200, json: { data: { job: job(state, null, null, { jobId: 1, title: 'Platform Engineer' }) } } };
      return base(c);
    });
    renderShortlist();
    await paneTitle('Platform Engineer');
    await userEvent.click(within(pane()).getByRole('button', { name: 'Interested' }));
    expect(await within(pane()).findByText('On your shortlist')).toBeInTheDocument();
    await paneTitle('Platform Engineer');
    expect(screen.getByRole('link', { name: 'Platform Engineer' })).toBeInTheDocument();
  });

  it('Interested_on_an_unlisted_job_adds_it_to_the_list', async () => {
    stubWide(true);
    let list = rows;
    let state = 'PASSED';
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'MarkInterested') {
        state = 'INTERESTED';
        list = [...rows, item({ jobId: 50, title: 'Bookmarked Role', company: 'Fabrikam Test Inc' })];
        return markOk;
      }
      if (op === 'JobDetail' && (c.body as { variables: { id: number } }).variables.id === 50)
        return { status: 200, json: { data: { job: job(state, null, null, { jobId: 50, title: 'Bookmarked Role' }) } } };
      return handler(list)(c);
    });
    renderShortlist(['/shortlist?job=50']);
    await paneTitle('Bookmarked Role');
    await userEvent.click(within(pane()).getByRole('button', { name: 'Interested' }));
    expect(await screen.findByRole('link', { name: 'Bookmarked Role' })).toBeInTheDocument();
    expect(await within(pane()).findByText('On your shortlist')).toBeInTheDocument();
  });
});
