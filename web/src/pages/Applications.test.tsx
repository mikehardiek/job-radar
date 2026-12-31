import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import Applications from './Applications';
import { mockFetch, operationOf } from '../test/fetchMock';
import { summary } from '../test/applicationFixtures';

type Row = ReturnType<typeof summary>;

function renderBoard({
  inMotion = [],
  pending = [],
  concluded = [],
  upcoming = [],
  upcomingFails = false,
}: { inMotion?: Row[]; pending?: Row[]; concluded?: Row[]; upcoming?: unknown[]; upcomingFails?: boolean }) {
  mockFetch((c) => {
    if (operationOf(c) === 'UpcomingRoundsList')
      return upcomingFails
        ? { status: 200, json: { data: null, errors: [{ message: 'boom' }] } }
        : { status: 200, json: { data: { upcomingRounds: upcoming } } };
    return operationOf(c) === 'ApplicationsList'
      ? {
          status: 200,
          json: { data: { applications: { __typename: 'ApplicationSections', inMotion, pending, concluded } } },
        }
      : undefined;
  });
  render(
    <ApolloProvider client={createClient()}>
      <MemoryRouter>
        <Applications />
      </MemoryRouter>
    </ApolloProvider>,
  );
}

const column = (name: string) => screen.getByRole('heading', { level: 2, name: new RegExp(`^${name}`) }).closest('section')!;
const loaded = () => screen.findByRole('heading', { level: 2, name: /^Applied/ });

describe('Applications board', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    sessionStorage.clear();
  });

  it('Board_puts_each_status_in_its_column', async () => {
    renderBoard({
      inMotion: [
        summary({ id: 1, company: 'Lead Test Co', status: 'LEAD', deadOn: null }),
        summary({ id: 3, company: 'Talking Test Co', status: 'INTERVIEWING', deadOn: null }),
        summary({ id: 5, company: 'Offer Test Co', status: 'OFFER', deadOn: null }),
      ],
      pending: [summary({ id: 2, company: 'Waiting Test Co' })],
    });
    await loaded();
    expect(within(column('Recruiter lead')).getByText('Lead Test Co')).toBeInTheDocument();
    expect(within(column('Applied')).getByText('Waiting Test Co')).toBeInTheDocument();
    expect(within(column('Interviewing')).getByText('Talking Test Co')).toBeInTheDocument();
    expect(within(column('Offer')).getByText('Offer Test Co')).toBeInTheDocument();
    expect(within(column('Applied')).queryByText('Talking Test Co')).toBeNull();
  });

  it('Lead_card_shows_Contacted_date', async () => {
    renderBoard({
      inMotion: [summary({ id: 6, company: 'Lead Test Co', status: 'LEAD', appliedOn: null, statusChangedOn: '2020-01-01', deadOn: null })],
    });
    await loaded();
    const card = within(column('Recruiter lead')).getByRole('link', { name: /Lead Test Co/ });
    expect(card).toHaveTextContent('Contacted Jan 1, 2020');
    expect(card).not.toHaveTextContent('Since');
  });

  it('Overdue_applied_card_is_flagged_and_fresh_is_not', async () => {
    renderBoard({
      pending: [
        summary({ id: 1, company: 'Stale Test Co', appliedOn: '2019-12-31', deadOn: '2020-01-01' }),
        summary({ id: 2, company: 'Fresh Test Co', deadOn: '2999-01-01' }),
      ],
    });
    await loaded();
    const stale = screen.getByRole('link', { name: /Stale Test Co/ });
    const fresh = screen.getByRole('link', { name: /Fresh Test Co/ });
    expect(stale).toHaveClass('overdue');
    expect(within(stale).getByText(/^No reply · \d+ days$/)).toHaveClass('warning');
    expect(fresh).not.toHaveClass('overdue');
    expect(fresh).toHaveTextContent('dead Jan 1, 2999');
    expect(fresh).not.toHaveTextContent('No reply');
  });

  it('Board_has_no_status_buttons', async () => {
    renderBoard({ pending: [summary({ id: 1, company: 'Stale Test Co', deadOn: '2020-01-01' })] });
    await loaded();
    expect(screen.queryByRole('button', { name: 'No response' })).toBeNull();
  });

  it('Board_offers_no_new_application_link', async () => {
    renderBoard({ pending: [summary({ id: 1, company: 'Waiting Test Co' })] });
    await loaded();
    expect(screen.queryByRole('link', { name: /new application|add application/i })).toBeNull();
    expect(document.querySelector('a[href="/applications/new"]')).toBeNull();
  });

  it('Card_links_to_its_application', async () => {
    renderBoard({
      inMotion: [summary({ id: 3, company: 'Talking Test Co', status: 'INTERVIEWING', deadOn: null, nextStep: 'Send references' })],
    });
    await loaded();
    const card = screen.getByRole('link', { name: /Talking Test Co/ });
    expect(card).toHaveAttribute('href', '/applications/3');
    expect(card).toHaveTextContent('→ Send references');
  });

  it('Column_shows_eight_then_more_button_expands', async () => {
    const pending = Array.from({ length: 10 }, (_, i) => summary({ id: 100 + i, company: `Many Test Co ${i}` }));
    renderBoard({ pending });
    await loaded();
    const applied = column('Applied');
    expect(within(applied).getAllByRole('link')).toHaveLength(8);
    await userEvent.click(within(applied).getByRole('button', { name: '+ 2 more' }));
    expect(within(applied).getAllByRole('link')).toHaveLength(10);
    expect(within(applied).queryByRole('button', { name: /more/ })).toBeNull();
  });

  it('Subtitle_counts_active_and_need_a_look', async () => {
    renderBoard({
      inMotion: [
        summary({ id: 1, status: 'LEAD', deadOn: null }),
        summary({ id: 2, status: 'INTERVIEWING', deadOn: null, manualNeeded: true }),
      ],
      pending: [summary({ id: 3, deadOn: '2020-01-01' }), summary({ id: 4 })],
    });
    expect(await screen.findByText('4 active · 2 need a look')).toBeInTheDocument();
  });

  it('Tabs_select_a_column_and_remember_it', async () => {
    renderBoard({
      inMotion: [summary({ id: 3, company: 'Talking Test Co', status: 'INTERVIEWING', deadOn: null })],
      pending: [summary({ id: 2 })],
    });
    await loaded();
    const tab = screen.getByRole('tab', { name: 'Interviewing 1' });
    expect(tab).toHaveAttribute('aria-selected', 'false');
    await userEvent.click(tab);
    expect(tab).toHaveAttribute('aria-selected', 'true');
    expect(document.querySelector('.board')).toHaveAttribute('data-selected', 'INTERVIEWING');
    expect(sessionStorage.getItem('jr.board.tab')).toBe('INTERVIEWING');
  });

  it('First_tab_is_first_non_empty_stage', async () => {
    renderBoard({ pending: [summary({ id: 1 }), summary({ id: 2 })] });
    await loaded();
    expect(screen.getByRole('tab', { name: 'Applied 2' })).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByRole('tab', { name: 'Recruiter lead 0' })).toHaveAttribute('aria-selected', 'false');
  });

  it('Empty_board_opens_on_first_tab', async () => {
    renderBoard({});
    await loaded();
    expect(screen.getByRole('tab', { name: 'Recruiter lead 0' })).toHaveAttribute('aria-selected', 'true');
  });

  it('Bad_stored_tab_falls_back', async () => {
    sessionStorage.setItem('jr.board.tab', 'NOPE');
    renderBoard({ pending: [summary({ id: 1 })] });
    await loaded();
    expect(screen.getByRole('tab', { name: 'Applied 1' })).toHaveAttribute('aria-selected', 'true');
  });

  it('Stored_tab_is_used', async () => {
    sessionStorage.setItem('jr.board.tab', 'OFFER');
    renderBoard({ pending: [summary({ id: 1 })] });
    await loaded();
    expect(screen.getByRole('tab', { name: 'Offer 0' })).toHaveAttribute('aria-selected', 'true');
  });

  it('Concluded_hidden_until_toggled_then_grouped', async () => {
    renderBoard({
      concluded: [
        summary({ id: 7, company: 'Nope Test Co', status: 'REJECTED', deadOn: null, statusChangedOn: '2020-02-03' }),
        summary({ id: 8, company: 'Left Test Co', status: 'WITHDRAWN', deadOn: null }),
      ],
    });
    await loaded();
    const toggle = screen.getByRole('button', { name: 'Concluded (2)' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByRole('heading', { level: 2, name: 'Concluded' })).toBeNull();
    await userEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    const section = screen.getByRole('heading', { level: 2, name: 'Concluded' }).closest('section')!;
    expect(within(section).getByRole('heading', { level: 3, name: /^Rejected/ })).toBeInTheDocument();
    expect(within(section).getByRole('heading', { level: 3, name: /^Withdrawn/ })).toBeInTheDocument();
    expect(within(section).queryByRole('heading', { level: 3, name: /^No response/ })).toBeNull();
    expect(within(section).getByRole('link', { name: 'Nope Test Co' })).toHaveAttribute('href', '/applications/7');
    expect(within(section).getByText('Feb 3, 2020')).toBeInTheDocument();
  });

  it('Empty_board_shows_four_empty_columns', async () => {
    renderBoard({});
    await loaded();
    expect(screen.getAllByText('Nothing here.')).toHaveLength(4);
    expect(screen.getByText('0 active')).toBeInTheDocument();
  });

  it('Upcoming_panel_sits_above_the_board_and_links_to_the_application', async () => {
    renderBoard({
      upcoming: [
        {
          __typename: 'UpcomingRound', company: 'Invented Labs', title: 'Platform Engineer', overdue: false,
          round: {
            __typename: 'RoundSummary', id: 1, applicationId: 9, on: '2026-12-15', at: '14:00', kind: 'technical', format: 'video',
            lengthMinutes: 90, status: 'scheduled', title: null, outcome: null, with: [],
          },
        },
      ],
    });
    const panel = await screen.findByRole('region', { name: 'Upcoming' });
    expect(within(panel).getByRole('link')).toHaveAttribute('href', '/applications/9');
    await loaded();
  });

  it('Upcoming_panel_is_absent_when_nothing_is_scheduled', async () => {
    renderBoard({});
    await loaded();
    expect(screen.queryByRole('region', { name: 'Upcoming' })).toBeNull();
  });

  it('Upcoming_panel_says_so_when_it_cannot_load', async () => {
    renderBoard({ upcomingFails: true });
    await loaded();
    expect(await screen.findByText('Could not load upcoming interviews.')).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Upcoming' })).toBeNull();
  });
});
