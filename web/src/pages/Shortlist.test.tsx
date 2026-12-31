import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import Shortlist from './Shortlist';
import { mockFetch, operationOf } from '../test/fetchMock';

function item(jobId: number, title: string, closed: boolean, takenDownAt: string | null = null) {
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
    closed,
    takenDownAt,
  };
}

describe('Shortlist', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Shortlist_shows_closed_since_you_saw_it_and_not_for_me', async () => {
    const { calls } = mockFetch((c) => {
      const op = operationOf(c);
      if (op === 'Shortlist')
        return { status: 200, json: { data: { shortlist: [item(3, 'Open Role', false), item(4, 'Gone Role', true)] } } };
      if (op === 'NotForMe') return { status: 200, json: { data: { notForMe: { __typename: 'MarkResult', undoToken: 'token-nfm' } } } };
      return undefined;
    });
    const user = userEvent.setup();
    const { container } = render(
      <ApolloProvider client={createClient()}>
        <MemoryRouter>
          <Shortlist />
        </MemoryRouter>
      </ApolloProvider>,
    );
    const gone = (await screen.findByRole('link', { name: 'Gone Role' })).closest('li')!;
    const open = screen.getByRole('link', { name: 'Open Role' }).closest('li')!;
    expect(within(gone).getByText('closed since you saw it')).toBeInTheDocument();
    expect(within(open).queryByText('closed since you saw it')).toBeNull();

    await user.click(within(open).getByRole('button', { name: 'Not for me' }));
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Open Role' })).toBeNull());
    expect(calls.find((c) => operationOf(c) === 'NotForMe')!.body).toMatchObject({ variables: { jobId: 3 } });
    expect(await screen.findByRole('status')).toBeInTheDocument();
    expect(container.textContent).not.toContain('—');
  });

  it('Shortlist_rows_have_one_not_for_me_button', async () => {
    mockFetch((c) =>
      operationOf(c) === 'Shortlist'
        ? { status: 200, json: { data: { shortlist: [item(3, 'Open Role', false), item(4, 'Other Role', false)] } } }
        : undefined,
    );
    render(
      <ApolloProvider client={createClient()}>
        <MemoryRouter>
          <Shortlist />
        </MemoryRouter>
      </ApolloProvider>,
    );
    const row = (await screen.findByRole('link', { name: 'Open Role' })).closest('li')!;
    expect(row).toHaveClass('inbox-row');
    expect(within(row).getAllByRole('button').map((b) => b.textContent)).toEqual(['Not for me']);
    expect(within(row).queryByRole('link', { name: 'Applied' })).toBeNull();
    expect(screen.getByText('2 jobs')).toBeInTheDocument();
  });

  it('Shortlist_marks_a_taken_down_posting', async () => {
    const at = '2026-12-03T07:15:00Z';
    mockFetch((c) =>
      operationOf(c) === 'Shortlist'
        ? { status: 200, json: { data: { shortlist: [item(3, 'Live Role', false), item(5, 'Pulled Role', false, at)] } } }
        : undefined,
    );
    const { container } = render(
      <ApolloProvider client={createClient()}>
        <MemoryRouter>
          <Shortlist />
        </MemoryRouter>
      </ApolloProvider>,
    );
    const pulled = (await screen.findByRole('link', { name: 'Pulled Role' })).closest('li')!;
    const live = screen.getByRole('link', { name: 'Live Role' }).closest('li')!;
    expect(within(pulled).getByText(`taken down (checked ${new Date(at).toLocaleString()})`)).toBeInTheDocument();
    expect(within(live).queryByText(/taken down/)).toBeNull();
    expect(container.textContent).not.toContain('—');
  });
});
