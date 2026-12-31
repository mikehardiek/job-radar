import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { mockFetch, operationOf } from '../test/fetchMock';
import type { Call } from '../test/fetchMock';
import { inboxData, item, renderInbox, jobDetailFor } from '../test/inboxFixtures';
import { setWide, stubWide } from '../test/matchMedia';
import { job } from '../test/jobFixtures';

const rows = [
  item({ jobId: 1, title: 'Platform Engineer', company: 'Northwind Test Co' }),
  item({ jobId: 2, title: 'Data Engineer', company: 'Contoso Test Ltd', isNew: false }),
];

function handler(list: unknown[] = rows, extra?: (c: Call) => { status: number; json?: unknown } | undefined) {
  const details = jobDetailFor(list as { jobId: number; title: string; company: string }[]);
  return (c: Call) => {
    const op = operationOf(c);
    if (op === 'Inbox') return { status: 200, json: inboxData(list) };
    if (op === 'InboxCount') return { status: 200, json: { data: { total: list.length, matching: list.length } } };
    return extra?.(c) ?? details(c);
  };
}

const pane = () => screen.getByRole('region', { name: 'Selected job' });
const paneTitle = async (title: string) =>
  expect(await within(pane()).findByRole('heading', { level: 2, name: title })).toBeInTheDocument();
const rowOf = (title: string) => screen.getByRole('link', { name: title }).closest('li')!;

describe('Inbox split view', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Wide_selects_first_job_and_shows_it_in_the_pane', async () => {
    stubWide(true);
    mockFetch(handler());
    renderInbox();
    await screen.findByRole('link', { name: 'Platform Engineer' });
    await paneTitle('Platform Engineer');
    expect(rowOf('Platform Engineer')).toHaveAttribute('aria-current', 'true');
    expect(rowOf('Data Engineer')).not.toHaveAttribute('aria-current');
  });

  it('Wide_clicking_a_title_selects_it_without_navigating', async () => {
    stubWide(true);
    mockFetch(handler());
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(screen.getByRole('link', { name: 'Data Engineer' }));
    await paneTitle('Data Engineer');
    expect(rowOf('Data Engineer')).toHaveAttribute('aria-current', 'true');
    expect(screen.getByRole('heading', { level: 1, name: 'Inbox' })).toBeInTheDocument();
  });

  it('Narrow_has_no_pane_and_titles_are_links', async () => {
    stubWide(false);
    mockFetch(handler());
    renderInbox();
    expect(await screen.findByRole('link', { name: 'Platform Engineer' })).toHaveAttribute('href', '/jobs/1');
    expect(screen.queryByRole('region', { name: 'Selected job' })).toBeNull();
  });

  it('Resize_to_narrow_hides_pane', async () => {
    stubWide(true);
    mockFetch(handler());
    renderInbox();
    await paneTitle('Platform Engineer');
    act(() => setWide(false));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Selected job' })).toBeNull());
    expect(screen.getByRole('link', { name: 'Data Engineer' })).toBeInTheDocument();
    act(() => setWide(true));
    await paneTitle('Platform Engineer');
  });

  it('Bad_job_param_shows_not_found_in_pane', async () => {
    stubWide(true);
    mockFetch(handler());
    renderInbox(['/?job=999']);
    expect(await within(await screen.findByRole('region', { name: 'Selected job' })).findByText('That job was not found.')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Platform Engineer' })).toBeInTheDocument();
  });

  it('Job_param_not_in_list_still_opens_in_pane', async () => {
    stubWide(true);
    mockFetch(handler(rows, jobDetailFor([{ jobId: 50, title: 'Bookmarked Role', company: 'Fabrikam Test Inc' }])));
    renderInbox(['/?job=50']);
    await screen.findByRole('link', { name: 'Platform Engineer' });
    await paneTitle('Bookmarked Role');
  });

  it('Filter_change_keeps_selection_if_listed_else_first', async () => {
    stubWide(true);
    const r3 = item({ jobId: 3, title: 'Gamma Role', company: 'Litware Test' });
    const r4 = item({ jobId: 4, title: 'Delta Role', company: 'Proseware Test' });
    let list: unknown[] = rows;
    const all = [...rows, r3, r4] as { jobId: number; title: string; company: string }[];
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Inbox') return { status: 200, json: inboxData(list) };
      if (op === 'InboxCount') return { status: 200, json: { data: { total: 4, matching: list.length } } };
      return jobDetailFor(all)(c);
    });
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(screen.getByRole('link', { name: 'Data Engineer' }));
    await paneTitle('Data Engineer');
    list = [rows[1], r3];
    await userEvent.click(screen.getByRole('button', { name: 'Has pay' }));
    await screen.findByRole('link', { name: 'Gamma Role' });
    await paneTitle('Data Engineer');
    list = [r4];
    await userEvent.click(screen.getByRole('button', { name: 'Has pay' }));
    await screen.findByRole('link', { name: 'Delta Role' });
    await paneTitle('Delta Role');
  });
});

const passOk = (c: Call) =>
  operationOf(c) === 'PassJob' ? { status: 200, json: { data: { pass: { __typename: 'MarkResult', undoToken: 'token-pass' } } } } : undefined;
const markOk = (c: Call) =>
  operationOf(c) === 'MarkInterested'
    ? { status: 200, json: { data: { markInterested: { __typename: 'MarkResult', undoToken: 'token-mark' } } } }
    : undefined;
const undoOk = (c: Call) =>
  operationOf(c) === 'UndoAction'
    ? { status: 200, json: { data: { undoAction: { __typename: 'UndoResult', undone: true, decisionRemoved: false } } } }
    : undefined;
const any =
  (...hs: ((c: Call) => { status: number; json?: unknown } | undefined)[]) =>
  (c: Call) => {
    for (const h of hs) {
      const r = h(c);
      if (r) return r;
    }
    return undefined;
  };
const paneButton = (name: string) => within(pane()).getByRole('button', { name });

describe('Inbox jump to the next job', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Pane_pass_jumps_to_next_job', async () => {
    stubWide(true);
    mockFetch(handler(rows, passOk));
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(paneButton('Pass'));
    await paneTitle('Data Engineer');
    expect(screen.queryByRole('link', { name: 'Platform Engineer' })).toBeNull();
    expect(await screen.findByRole('status')).toHaveTextContent('Passed');
  });

  it('Pane_interested_hides_row_offers_undo_and_jumps', async () => {
    stubWide(true);
    const { calls } = mockFetch(handler(rows, any(markOk, undoOk)));
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(paneButton('Interested'));
    await paneTitle('Data Engineer');
    expect(calls.find((c) => operationOf(c) === 'MarkInterested')!.body).toMatchObject({ variables: { jobId: 1 } });
    expect(await screen.findByRole('status')).toHaveTextContent('Marked interested');
    await userEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect(await screen.findByRole('link', { name: 'Platform Engineer' })).toBeInTheDocument();
    await paneTitle('Data Engineer');
  });

  it('Pane_on_last_row_jumps_up', async () => {
    stubWide(true);
    mockFetch(handler(rows, passOk));
    renderInbox(['/?job=2']);
    await paneTitle('Data Engineer');
    await userEvent.click(paneButton('Pass'));
    await paneTitle('Platform Engineer');
  });

  it('Last_job_sorted_shows_nothing_new_in_pane', async () => {
    stubWide(true);
    mockFetch(handler([rows[0]], passOk));
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(paneButton('Pass'));
    expect(await within(pane()).findByText('Nothing new to sort.')).toBeInTheDocument();
  });

  it('Pane_pass_company_jumps_past_that_company', async () => {
    stubWide(true);
    const list = [
      item({ jobId: 1, title: 'Alpha Role', company: 'A Test Co' }),
      item({ jobId: 2, title: 'Beta Role', company: 'a test co ' }),
      item({ jobId: 3, title: 'Gamma Role', company: 'B Test Co' }),
    ];
    const { calls } = mockFetch(handler(list, passOk));
    renderInbox();
    await paneTitle('Alpha Role');
    await userEvent.click(paneButton('Pass, never show this company'));
    await paneTitle('Gamma Role');
    expect(calls.find((c) => operationOf(c) === 'PassJob')!.body).toMatchObject({ variables: { jobId: 1, excludeCompany: true } });
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Beta Role' })).toBeNull());
    expect(screen.queryByRole('link', { name: 'Alpha Role' })).toBeNull();
  });

  it('Row_pass_on_selected_row_jumps', async () => {
    stubWide(true);
    mockFetch(handler(rows, passOk));
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(within(rowOf('Platform Engineer')).getByRole('button', { name: 'Pass' }));
    await paneTitle('Data Engineer');
  });

  it('Row_pass_on_other_row_keeps_selection', async () => {
    stubWide(true);
    mockFetch(handler(rows, passOk));
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(within(rowOf('Data Engineer')).getByRole('button', { name: 'Pass' }));
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Data Engineer' })).toBeNull());
    await paneTitle('Platform Engineer');
    expect(rowOf('Platform Engineer')).toHaveAttribute('aria-current', 'true');
  });

  it('Pane_action_on_job_not_in_list_reloads_and_stays', async () => {
    stubWide(true);
    let state = 'PASSED';
    const details = (c: Call) =>
      operationOf(c) === 'JobDetail' && (c.body as { variables: { id: number } }).variables.id === 50
        ? { status: 200, json: { data: { job: job(state, null, null, { jobId: 50, title: 'Bookmarked Role' }) } } }
        : undefined;
    mockFetch(
      handler(
        rows,
        any(details, (c) => {
          const r = markOk(c);
          if (r) state = 'INTERESTED';
          return r;
        }),
      ),
    );
    renderInbox(['/?job=50']);
    await paneTitle('Bookmarked Role');
    expect(within(pane()).getByText('Passed')).toBeInTheDocument();
    await userEvent.click(paneButton('Interested'));
    expect(await within(pane()).findByText('On your shortlist')).toBeInTheDocument();
    await paneTitle('Bookmarked Role');
  });

  it('Jump_loads_next_page_when_needed', async () => {
    stubWide(true);
    const second = item({ jobId: 9, title: 'Next Page Role', company: 'Litware Test' });
    const { calls } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Inbox') {
        const after = (c.body as { variables: { after?: string | null } }).variables.after;
        return { status: 200, json: after ? inboxData([second]) : inboxData([rows[0]], true) };
      }
      if (op === 'InboxCount') return { status: 200, json: { data: { total: 2, matching: 2 } } };
      return passOk(c) ?? jobDetailFor([rows[0], second] as never)(c);
    });
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(paneButton('Pass'));
    await paneTitle('Next Page Role');
    expect(calls.some((c) => operationOf(c) === 'Inbox' && (c.body as { variables: { after?: string } }).variables.after === 'c1')).toBe(true);
  });
});

describe('Inbox refresh on return', () => {
  afterEach(() => vi.unstubAllGlobals());

  function paged() {
    const second = item({ jobId: 9, title: 'Next Page Role', company: 'Litware Test' });
    return mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Inbox') {
        const after = (c.body as { variables: { after?: string | null } }).variables.after;
        return { status: 200, json: after ? inboxData([second]) : inboxData([rows[0]], true) };
      }
      if (op === 'InboxCount') return { status: 200, json: { data: { total: 2, matching: 2 } } };
      return jobDetailFor([rows[0], second] as never)(c);
    });
  }

  it('Wide_refresh_on_return_keeps_loaded_pages', async () => {
    stubWide(true);
    const { calls } = paged();
    renderInbox();
    await paneTitle('Platform Engineer');
    await userEvent.click(screen.getByRole('button', { name: 'Load more' }));
    await screen.findByRole('link', { name: 'Next Page Role' });
    const before = calls.length;
    act(() => {
      window.dispatchEvent(new Event('focus'));
    });
    await waitFor(() => expect(calls.slice(before).some((c) => operationOf(c) === 'InboxCount')).toBe(true));
    await waitFor(() => expect(calls.slice(before).some((c) => operationOf(c) === 'JobDetail')).toBe(true));
    expect(calls.slice(before).some((c) => operationOf(c) === 'Inbox')).toBe(false);
    expect(screen.getByRole('link', { name: 'Next Page Role' })).toBeInTheDocument();
    expect(rowOf('Platform Engineer')).toHaveAttribute('aria-current', 'true');
  });

  it('Narrow_refresh_on_return_reloads_the_list', async () => {
    stubWide(false);
    const { calls } = paged();
    renderInbox();
    await screen.findByRole('link', { name: 'Platform Engineer' });
    const before = calls.length;
    act(() => {
      window.dispatchEvent(new Event('focus'));
    });
    await waitFor(() => expect(calls.slice(before).some((c) => operationOf(c) === 'Inbox')).toBe(true));
  });
});

describe('Inbox review fixes', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Pass_company_on_last_group_never_opens_a_job_of_that_company', async () => {
    stubWide(true);
    const list = [
      item({ jobId: 1, title: 'Alpha Role', company: 'A Test Co' }),
      item({ jobId: 2, title: 'Beta Role', company: 'A Test Co' }),
    ];
    let release: () => void = () => undefined;
    const gate = new Promise<void>((r) => (release = r));
    const { fn } = mockFetch(handler(list, passOk));
    const base = fn.getMockImplementation()!;
    fn.mockImplementation(async (input, init) => {
      if (typeof init?.body === 'string' && init.body.includes('"PassJob"')) await gate;
      return base(input, init);
    });
    renderInbox();
    await paneTitle('Alpha Role');
    await userEvent.click(paneButton('Pass, never show this company'));
    await new Promise((r) => setTimeout(r, 100));
    expect(within(pane()).queryByRole('heading', { name: 'Beta Role' })).toBeNull();
    release();
    expect(await within(pane()).findByText('Nothing new to sort.')).toBeInTheDocument();
    expect(within(pane()).queryByRole('heading', { name: 'Beta Role' })).toBeNull();
  });

  it('Pane_section_headings_sit_below_the_job_title', async () => {
    stubWide(true);
    mockFetch(handler());
    renderInbox();
    await paneTitle('Platform Engineer');
    expect(within(pane()).getByRole('heading', { level: 3, name: 'Why this score' })).toBeInTheDocument();
    expect(within(pane()).getByRole('heading', { level: 3, name: 'Posting' })).toBeInTheDocument();
  });
});
