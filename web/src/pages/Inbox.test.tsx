import { afterEach, describe, expect, it, vi } from 'vitest';
import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { shortAge } from '../components/InboxRow';
import { mockFetch, operationOf } from '../test/fetchMock';
import type { Call } from '../test/fetchMock';
import { inboxData, item, renderInbox } from '../test/inboxFixtures';

const two = [item(), item({ jobId: 2, title: 'Data Engineer', company: 'Contoso Test Ltd', isNew: false, flags: [], stackHits: [] })];

function handler(extra?: (c: Call) => { status: number; json?: unknown } | undefined) {
  return (c: Call) => {
    const op = operationOf(c);
    if (op === 'Inbox') return { status: 200, json: inboxData(two) };
    if (op === 'MarkInterested') return { status: 200, json: { data: { markInterested: { __typename: 'MarkResult', undoToken: 'token-mark' } } } };
    if (op === 'PassJob') return { status: 200, json: { data: { pass: { __typename: 'MarkResult', undoToken: 'token-pass' } } } };
    return extra?.(c);
  };
}

describe('Inbox', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Row_shows_title_pay_company_meta_and_one_pass_button', async () => {
    mockFetch(handler());
    renderInbox();
    const row = (await screen.findByRole('link', { name: 'Platform Engineer' })).closest('li')!;
    expect(row).toHaveClass('inbox-row');
    expect(within(row).getByRole('link', { name: 'Platform Engineer' })).toHaveAttribute('href', '/jobs/1');
    expect(within(row).getByText('$120k to $150k')).toHaveClass('inbox-pay');
    expect(within(row).getByText('Northwind Test Co')).toHaveClass('inbox-company');
    expect(within(row).getByText('Springfield, IL')).toBeInTheDocument();
    expect(within(row).getByText('3d')).toBeInTheDocument();
    expect(within(row).getByLabelText('Score 82')).toHaveClass('inbox-score');
    expect(within(row).getByLabelText('Score 82')).toHaveTextContent('82');
    expect(within(row).queryByText('score 82')).toBeNull();
    expect(within(row).getByText('New')).toBeInTheDocument();
    expect(within(row).getByText('Python')).toBeInTheDocument();
    expect(within(row).getByText('agency')).toBeInTheDocument();
    expect(within(row).getAllByRole('button').map((b) => b.textContent)).toEqual(['Pass']);
    const other = screen.getByRole('link', { name: 'Data Engineer' }).closest('li')!;
    expect(within(other).queryByText('New')).toBeNull();
  });

  it('Row_without_pay_says_no_pay_listed', async () => {
    mockFetch((c) => (operationOf(c) === 'Inbox' ? { status: 200, json: inboxData([item({ pay: null })]) } : undefined));
    renderInbox();
    const row = (await screen.findByRole('link', { name: 'Platform Engineer' })).closest('li')!;
    expect(within(row).getByText('No pay listed')).toHaveClass('inbox-nopay');
  });

  it('shortAge_formats_days', () => {
    expect(shortAge(0)).toBe('today');
    expect(shortAge(1)).toBe('1d');
    expect(shortAge(12)).toBe('12d');
  });

  it('Nothing_new_to_sort_only_when_there_is_no_next_page', async () => {
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Inbox') return { status: 200, json: inboxData([item()], true) };
      if (op === 'PassJob') return { status: 200, json: { data: { pass: { __typename: 'MarkResult', undoToken: 'token-pass' } } } };
      return undefined;
    });
    const user = userEvent.setup();
    renderInbox();
    const row = (await screen.findByRole('link', { name: 'Platform Engineer' })).closest('li')!;
    await user.click(within(row).getByRole('button', { name: 'Pass' }));
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Platform Engineer' })).toBeNull());
    // Every loaded row is sorted, but more pages exist: not "nothing new".
    expect(screen.queryByText('Nothing new to sort.')).toBeNull();
    expect(screen.getByRole('button', { name: 'Load more' })).toBeInTheDocument();
  });

  it('Pass_removes_row_and_offers_undo', async () => {
    const { calls } = mockFetch(
      handler((c) =>
        operationOf(c) === 'UndoAction'
          ? { status: 200, json: { data: { undoAction: { __typename: 'UndoResult', undone: true, decisionRemoved: false } } } }
          : undefined,
      ),
    );
    const user = userEvent.setup();
    renderInbox();
    const second = (await screen.findByRole('link', { name: 'Data Engineer' })).closest('li')!;
    await user.click(within(second).getByRole('button', { name: 'Pass' }));
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Data Engineer' })).toBeNull());
    expect(await screen.findByText('Passed')).toBeInTheDocument();
    expect(calls.find((c) => operationOf(c) === 'PassJob')!.body).toMatchObject({
      variables: { jobId: 2, excludeCompany: false },
    });
    await user.click(screen.getByRole('button', { name: 'Undo' }));
    expect(await screen.findByRole('link', { name: 'Data Engineer' })).toBeInTheDocument();
    expect(calls.find((c) => operationOf(c) === 'UndoAction')!.body).toMatchObject({ variables: { jobId: 2, undoToken: 'token-pass' } });
    expect(screen.getByRole('status')).toHaveTextContent('Undone.');
  });

  it('Double_tap_sends_one_mutation', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((r) => (release = r));
    const { calls, fn } = mockFetch(handler());
    const base = fn.getMockImplementation()!;
    fn.mockImplementation(async (input, init) => {
      const res = await base(input, init);
      if (typeof init?.body === 'string' && init.body.includes('"PassJob"')) await gate;
      return res;
    });
    renderInbox();
    const row = (await screen.findByRole('link', { name: 'Platform Engineer' })).closest('li')!;
    const button = within(row).getByRole('button', { name: 'Pass' });
    button.click();
    button.click();
    // The row leaves the list at the first tap, so no button remains to tap again.
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Platform Engineer' })).toBeNull());
    button.click();
    release();
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Platform Engineer' })).toBeNull());
    expect(calls.filter((c) => operationOf(c) === 'PassJob')).toHaveLength(1);
  });

  it('Failed_mark_brings_the_row_back_with_a_message', async () => {
    mockFetch((c) => (operationOf(c) === 'PassJob' ? { status: 500, json: {} } : handler()(c)));
    const user = userEvent.setup();
    renderInbox();
    const row = (await screen.findByRole('link', { name: 'Platform Engineer' })).closest('li')!;
    await user.click(within(row).getByRole('button', { name: 'Pass' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('That did not go through');
    expect(screen.getByRole('link', { name: 'Platform Engineer' })).toBeInTheDocument();
  });

  it('Shows_how_many_jobs_the_inbox_holds_and_reads_it_again_after_sorting', async () => {
    let total = 292;
    const { calls } = mockFetch((c) =>
      operationOf(c) === 'InboxCount' ? { status: 200, json: { data: { total, matching: total } } } : handler()(c),
    );
    const user = userEvent.setup();
    renderInbox();
    expect(await screen.findByText('292 jobs')).toBeInTheDocument();
    total = 291;
    const row = (await screen.findByRole('link', { name: 'Platform Engineer' })).closest('li')!;
    await user.click(within(row).getByRole('button', { name: 'Pass' }));
    expect(await screen.findByText('291 jobs')).toBeInTheDocument();
    expect(calls.filter((c) => operationOf(c) === 'InboxCount').length).toBeGreaterThanOrEqual(2);
  });

  it('With_filters_the_count_shows_matching_of_total', async () => {
    const { calls } = mockFetch((c) =>
      operationOf(c) === 'InboxCount' ? { status: 200, json: { data: { total: 1200, matching: 41 } } } : handler()(c),
    );
    const user = userEvent.setup();
    renderInbox();
    expect(await screen.findByText('1,200 jobs')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'New only' }));
    expect(await screen.findByText('41 of 1,200 jobs match these filters')).toBeInTheDocument();
    const last = calls.filter((c) => operationOf(c) === 'InboxCount').at(-1)!;
    expect(last.body).toMatchObject({ variables: { filter: { newOnly: true } } });
  });

  it('Filter_chips_send_the_filter_input', async () => {
    const { calls } = mockFetch(handler());
    const user = userEvent.setup();
    renderInbox();
    await screen.findByRole('link', { name: 'Platform Engineer' });
    await user.click(screen.getByRole('button', { name: 'New only' }));
    await user.click(screen.getByRole('button', { name: 'More filters' }));
    await user.selectOptions(screen.getByLabelText('Employer'), 'direct');
    await user.selectOptions(screen.getByLabelText('Flag'), 'agency');
    await waitFor(() => {
      const last = calls.filter((c) => operationOf(c) === 'Inbox').at(-1)!;
      expect(last.body).toMatchObject({
        variables: { filter: { newOnly: true, employerType: 'direct', flags: ['agency'] } },
      });
    });
    expect(screen.getByRole('button', { name: 'New only' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('Filters_fit_one_row_with_employer_and_flag_behind_more', async () => {
    mockFetch(handler());
    const user = userEvent.setup();
    renderInbox();
    await screen.findByRole('link', { name: 'Platform Engineer' });

    // One row: the three daily filters and a More button; no employer or flag buttons.
    const group = screen.getByRole('group', { name: 'Filters' });
    expect(within(group).getAllByRole('button').map((b) => b.textContent)).toEqual([
      'New only',
      'Has pay',
      'Stack hit',
      'More filters',
    ]);
    expect(screen.queryByLabelText('Employer')).toBeNull();
    const more = screen.getByRole('button', { name: 'More filters' });
    expect(more).toHaveAttribute('aria-expanded', 'false');

    // Open, pick an employer type, close: the button counts what is hidden.
    await user.click(more);
    expect(more).toHaveAttribute('aria-expanded', 'true');
    await user.selectOptions(screen.getByLabelText('Employer'), 'direct');
    await user.click(more);
    expect(screen.queryByLabelText('Employer')).toBeNull();
    expect(screen.getByRole('button', { name: 'More filters (1)' })).toBeInTheDocument();

    // Back to any: the count goes away.
    await user.click(screen.getByRole('button', { name: 'More filters (1)' }));
    await user.selectOptions(screen.getByLabelText('Employer'), '');
    expect(screen.getByRole('button', { name: 'More filters' })).toBeInTheDocument();
  });

  it('No_em_dash_in_rendered_text', async () => {
    mockFetch(handler());
    const { container } = renderInbox();
    await screen.findByRole('link', { name: 'Platform Engineer' });
    expect(container.textContent).not.toContain('—');
  });

});
