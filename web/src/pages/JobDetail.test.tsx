import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import JobDetail from './JobDetail';
import { mockFetch, operationOf } from '../test/fetchMock';
import { hostile, job } from '../test/jobFixtures';

function renderDetail() {
  return render(
    <ApolloProvider client={createClient()}>
      <MemoryRouter initialEntries={['/jobs/7']}>
        <Routes>
          <Route path="/jobs/:id" element={<JobDetail />} />
        </Routes>
      </MemoryRouter>
    </ApolloProvider>,
  );
}

describe('JobDetail', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Detail_renders_only_the_sanitized_field_as_html', async () => {
    mockFetch((c) => (operationOf(c) === 'JobDetail' ? { status: 200, json: { data: { job: job() } } } : undefined));
    const { container } = renderDetail();
    const mark = await screen.findByText('Python', { selector: 'mark' });
    expect(mark.closest('.posting')).not.toBeNull();
    // Every other field is text, never markup.
    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent(hostile);
    expect(screen.getByText('<b>direct</b>')).toBeInTheDocument();
    expect(container.querySelector('script')).toBeNull();
    expect(container.querySelector('dd b')).toBeNull();
    expect(container.querySelector('.posting')!.querySelectorAll('*').length).toBe(2);
    // http(s) links only: the javascript: apply URL is not rendered as a link.
    expect(screen.getByRole('link', { name: 'Open the posting' })).toHaveAttribute('href', 'https://example.test/jobs/7');
    expect(screen.queryByRole('link', { name: 'Open the apply page' })).toBeNull();
    expect(container.textContent).not.toContain('—');
  });

  it('Detail_says_when_the_posting_was_taken_down', async () => {
    const at = '2026-12-03T07:15:00Z';
    mockFetch((c) =>
      operationOf(c) === 'JobDetail' ? { status: 200, json: { data: { job: job('INTERESTED', null, at) } } } : undefined,
    );
    const { container } = renderDetail();
    const notice = await screen.findByText(`This posting has been taken down (checked ${new Date(at).toLocaleString()})`);
    // Near the top: before the posting text and the actions.
    const posting = container.querySelector('.posting')!;
    expect(notice.compareDocumentPosition(posting) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(container.textContent).not.toContain('—');
  });

  it('Detail_of_a_listed_posting_has_no_taken_down_notice', async () => {
    mockFetch((c) => (operationOf(c) === 'JobDetail' ? { status: 200, json: { data: { job: job() } } } : undefined));
    renderDetail();
    await screen.findByText('Why this score');
    expect(screen.queryByText(/taken down/)).toBeNull();
  });

  it('Reasons_show_the_server_text_once_with_its_points', async () => {
    mockFetch((c) => (operationOf(c) === 'JobDetail' ? { status: 200, json: { data: { job: job() } } } : undefined));
    const { container } = renderDetail();
    await screen.findByText('Why this score');
    const items = Array.from(container.querySelectorAll('.reasons li')).map((li) => li.textContent);
    expect(items).toEqual(['stack hits 2 (+24)', 'IaC mentioned (-6)', 'salary published']);
  });

  it('Missing_job_says_so', async () => {
    mockFetch((c) => (operationOf(c) === 'JobDetail' ? { status: 200, json: { data: { job: null } } } : undefined));
    renderDetail();
    expect(await screen.findByText('That job was not found.')).toBeInTheDocument();
  });

  it('Detail_shows_stack_hits_flags_and_sorting_buttons_with_undo', async () => {
    let state = 'NEW';
    const { calls } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'JobDetail') return { status: 200, json: { data: { job: job(state) } } };
      if (op === 'MarkInterested') {
        state = 'INTERESTED';
        return { status: 200, json: { data: { markInterested: { __typename: 'MarkResult', undoToken: 'token-mark' } } } };
      }
      if (op === 'PassJob') {
        state = 'PASSED';
        return { status: 200, json: { data: { pass: { __typename: 'MarkResult', undoToken: 'token-pass' } } } };
      }
      if (op === 'UndoAction') {
        state = 'NEW';
        return { status: 200, json: { data: { undoAction: { __typename: 'UndoResult', undone: true, decisionRemoved: false } } } };
      }
      return undefined;
    });
    const user = userEvent.setup();
    renderDetail();
    await screen.findByText('Python', { selector: 'mark' });
    expect(screen.getByLabelText('Stack hits')).toHaveTextContent('SQL');
    expect(screen.getByLabelText('Flags')).toHaveTextContent('agency');

    await user.click(screen.getByRole('button', { name: 'Interested' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Marked interested');
    expect(calls.find((c) => operationOf(c) === 'MarkInterested')!.body).toMatchObject({ variables: { jobId: 7 } });
    // The page reloads the job and shows where it now stands.
    expect(await screen.findByText('On your shortlist')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Pass' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Undo' }));
    expect(await screen.findByRole('button', { name: 'Pass' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Pass, never show this company' }));
    await waitFor(() => expect(calls.some((c) => operationOf(c) === 'PassJob')).toBe(true));
    expect(calls.find((c) => operationOf(c) === 'PassJob')!.body).toMatchObject({
      variables: { jobId: 7, excludeCompany: true },
    });
  });

  it.each([
    ['NEW', null, 'In your inbox', ['Interested', 'Pass', 'Pass, never show this company'], false],
    ['INTERESTED', null, 'On your shortlist', ['Not for me'], false],
    ['PASSED', null, 'Passed', ['Interested'], false],
    ['APPLIED', 12, 'Applied', [], true],
  ])('Detail_in_state_%s_shows_it_and_offers_only_what_fits', async (state, appId, label, buttons, hasApplication) => {
    mockFetch((c) => (operationOf(c) === 'JobDetail' ? { status: 200, json: { data: { job: job(state as string, appId as number | null) } } } : undefined));
    renderDetail();
    expect(await screen.findByText(label as string, { selector: '.job-state' })).toBeInTheDocument();
    const all = ['Interested', 'Pass', 'Pass, never show this company', 'Not for me'];
    for (const name of all) {
      if ((buttons as string[]).includes(name)) expect(screen.getByRole('button', { name })).toBeInTheDocument();
      else expect(screen.queryByRole('button', { name })).toBeNull();
    }
    // Applying is recorded through Claude's connector; the web never offers it.
    expect(screen.queryByRole('link', { name: 'I applied' })).toBeNull();
    if (hasApplication) {
      expect(screen.getByRole('link', { name: 'Open the application' })).toHaveAttribute('href', '/applications/12');
    } else {
      expect(screen.queryByRole('link', { name: 'Open the application' })).toBeNull();
    }
  });

  it('Interested_that_changed_nothing_offers_no_undo', async () => {
    const user = userEvent.setup();
    mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'JobDetail') return { status: 200, json: { data: { job: job('PASSED') } } };
      if (op === 'MarkInterested') return { status: 200, json: { data: { markInterested: { __typename: 'MarkResult', undoToken: null } } } };
      return undefined;
    });
    renderDetail();
    await user.click(await screen.findByRole('button', { name: 'Interested' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Marked interested');
    expect(screen.queryByRole('button', { name: 'Undo' })).toBeNull();
  });
});
