import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient } from '../apollo';
import Application from './Application';
import { mockFetch, operationOf, type Call } from '../test/fetchMock';
import { answer, contact, detail, note, round } from '../test/applicationFixtures';

function renderPage() {
  return render(
    <ApolloProvider client={createClient()}>
      <MemoryRouter initialEntries={['/applications/9']}>
        <Routes>
          <Route path="/applications/:id" element={<Application />} />
          <Route path="/applications" element={<p>Applications list</p>} />
        </Routes>
      </MemoryRouter>
    </ApolloProvider>,
  );
}

const q = (state: () => unknown) => (c: Call) =>
  operationOf(c) === 'ApplicationPage' ? { status: 200, json: { data: { application: state() } } } : undefined;

const editButtons = /set status|add note|save|delete|correct|upload|undo applied|edit|move/i;

/** Nothing on the page can change the application: no edit buttons and no text, date or choice inputs. */
function expectViewOnly(container: HTMLElement) {
  expect(screen.queryByRole('button', { name: editButtons })).toBeNull();
  expect(screen.queryAllByRole('textbox')).toHaveLength(0);
  expect(container.querySelector('input, textarea, select, form')).toBeNull();
}

describe('Application', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('Shows_everything_read_only_with_no_edit_controls', async () => {
    const dana = contact(1, 'Dana Example', { role: 'Recruiter' });
    const state = detail(
      {
        files: [
          {
            __typename: 'ApplicationFileInfo',
            id: 4,
            kind: 'resume',
            fileName: 'cv.pdf',
            sizeBytes: 2048,
            uploadedAt: '2026-11-20T10:00:00Z',
          },
        ],
        answers: [answer(2, 1, 'Second?', 'two'), answer(1, 0, 'Why this team?', 'Build tooling is the work I enjoy most.')],
        notes: [note(1, '2026-11-21', 'Older note.'), note(2, '2026-11-25', 'Recruiter screen booked.')],
        legacyNotes: 'Carried over text.',
        contacts: [dana],
        rounds: [round(1, '2026-12-15', { with: [dana] })],
        prepHtml: '<h2>Study list</h2><p>Review caching.</p>',
      },
      {
        status: 'INTERVIEWING',
        deadOn: null,
        whereItStands: 'Waiting on the panel',
        comp: '150k base',
        nextStep: 'Send references',
        resumeVariant: 'Backend v2',
      },
    );
    const { calls } = mockFetch(q(() => state));
    const user = userEvent.setup();
    const { container } = renderPage();

    const bar = await screen.findByLabelText('Status bar');
    expect(within(bar).getByText('Interviewing')).toBeInTheDocument();
    expect(within(bar).getByText('In motion')).toBeInTheDocument();
    expect(within(bar).getByText(/since 2026-11-20/)).toBeInTheDocument();

    const details = screen.getByRole('region', { name: 'Details' });
    expect(details).toHaveTextContent('Waiting on the panel');
    expect(details).toHaveTextContent('150k base');
    expect(details).toHaveTextContent('Send references');
    expect(details).toHaveTextContent('Backend v2');

    expect(screen.getByRole('tabpanel', { name: 'Posting' })).toHaveTextContent('Frozen posting body.');
    expect(screen.getByRole('link', { name: 'Open the posting' })).toHaveAttribute('href', 'https://example.test/jobs/5');
    expectViewOnly(container);

    await user.click(screen.getByRole('tab', { name: 'What I sent' }));
    const sent = screen.getByRole('tabpanel', { name: 'What I sent' });
    expect(within(sent).getByRole('link', { name: 'cv.pdf' })).toHaveAttribute('href', '/api/applications/9/files/4');
    const answers = within(sent).getAllByTestId('answer-item');
    expect(answers[0]).toHaveTextContent('Why this team?');
    expect(answers[0]).toHaveTextContent('Build tooling is the work I enjoy most.');
    expect(answers[1]).toHaveTextContent('Second?');
    expectViewOnly(container);

    await user.click(screen.getByRole('tab', { name: 'Notes' }));
    const notes = screen.getByRole('tabpanel', { name: 'Notes' });
    const items = within(notes).getAllByTestId('note-item');
    expect(items[0]).toHaveTextContent('2026-11-25');
    expect(items[0]).toHaveTextContent('Recruiter screen booked.');
    expect(items[1]).toHaveTextContent('Older note.');
    expect(notes).toHaveTextContent('Carried over text.');
    expectViewOnly(container);

    await user.click(screen.getByRole('tab', { name: 'Interviews' }));
    const interviews = screen.getByRole('tabpanel', { name: 'Interviews' });
    expect(within(interviews).getByRole('list', { name: 'Rounds' })).toHaveTextContent('Tue 12/15');
    expect(interviews).toHaveTextContent('Dana Example');
    expectViewOnly(container);

    await user.click(screen.getByRole('tab', { name: 'Prep' }));
    expect(within(screen.getByRole('tabpanel', { name: 'Prep' })).getByRole('heading', { name: 'Study list' })).toBeInTheDocument();
    expectViewOnly(container);

    // Only the page query was sent.
    expect(calls.every((c) => operationOf(c) === 'ApplicationPage')).toBe(true);
  });

  it('Shows_the_Not_submitted_status', async () => {
    mockFetch(q(() => detail({}, { status: 'NOT_SUBMITTED', deadOn: null })));
    renderPage();
    const bar = await screen.findByLabelText('Status bar');
    expect(within(bar).getByText('Not submitted')).toBeInTheDocument();
    expect(within(bar).getByText('Concluded')).toBeInTheDocument();
  });

  it('A_row_without_posting_text_offers_no_way_to_add_it', async () => {
    mockFetch(q(() => detail({ posting: null }, { jobId: null, manualNeeded: true })));
    const { container } = renderPage();
    expect(await screen.findByText('No posting copy was kept for this application.')).toBeInTheDocument();
    expect(screen.getByText('details needed')).toBeInTheDocument();
    expectViewOnly(container);
  });

  it('Empty_lists_say_so', async () => {
    mockFetch(q(() => detail()));
    const user = userEvent.setup();
    renderPage();
    await user.click(await screen.findByRole('tab', { name: 'What I sent' }));
    expect(screen.getByText('No files yet.')).toBeInTheDocument();
    expect(screen.getByText('No form questions saved.')).toBeInTheDocument();
    await user.click(screen.getByRole('tab', { name: 'Notes' }));
    expect(screen.getByText('No notes yet.')).toBeInTheDocument();
  });

  it('Application_page_shows_Contacted_for_a_lead', async () => {
    mockFetch(
      q(() => detail({}, { status: 'LEAD', jobId: null, appliedOn: null, statusChangedOn: '2026-12-01', deadOn: null })),
    );
    renderPage();
    const bar = await screen.findByLabelText('Status bar');
    expect(within(bar).getByText('Recruiter lead')).toBeInTheDocument();
    expect(within(bar).getByText('In motion')).toBeInTheDocument();
    expect(within(bar).getByText(/Contacted 2026-12-01/)).toBeInTheDocument();
    expect(within(bar).queryByText(/since/i)).toBeNull();
  });

  it('Reposted_on_shown_when_present', async () => {
    mockFetch(q(() => detail({ repostedOn: '2026-11-10' })));
    renderPage();
    expect(await screen.findByText('Reposted on 2026-11-10')).toBeInTheDocument();
  });

  it('Reposted_on_absent_when_null', async () => {
    mockFetch(q(() => detail()));
    const { container } = renderPage();
    await screen.findByLabelText('Status bar');
    expect(screen.queryByText(/Reposted on/)).toBeNull();
    expect(container.textContent).not.toContain('—');
  });

  it('Interviews_tab_lists_rounds_soonest_first_and_contacts_with_links_and_no_controls', async () => {
    const dana = contact(1, 'Dana Example', {
      role: 'CTO',
      email: 'dana@example.test',
      linkedInUrl: 'https://www.linkedin.com/in/dana-example',
    });
    const state = detail({
      contacts: [dana],
      rounds: [
        round(2, '2026-12-20', { with: [dana] }),
        round(1, '2026-12-15', { status: 'done', outcome: 'moving_on' }, { questionsAsked: 'Asked about caching.' }),
      ],
    });
    mockFetch(q(() => state));
    const user = userEvent.setup();
    renderPage();
    await user.click(await screen.findByRole('tab', { name: 'Interviews' }));
    const panel = screen.getByRole('tabpanel', { name: 'Interviews' });
    const rounds = within(panel).getByRole('list', { name: 'Rounds' });
    const items = within(rounds).getAllByRole('listitem');
    expect(items[0]).toHaveTextContent('Tue 12/15');
    expect(items[1]).toHaveTextContent('Sun 12/20');
    expect(within(panel).getByText('Asked about caching.')).toBeInTheDocument();
    expect(within(panel).getByRole('link', { name: 'dana@example.test' })).toHaveAttribute('href', 'mailto:dana@example.test');
    expect(within(panel).getByRole('link', { name: /LinkedIn/ })).toHaveAttribute('rel', 'noopener noreferrer');
    expect(within(panel).queryAllByRole('button')).toHaveLength(0);
    expect(panel.querySelector('input, textarea, select, form')).toBeNull();
  });

  it('Prep_tab_renders_the_prep_document', async () => {
    mockFetch(q(() => detail({ prepHtml: '<h2>Study list</h2><p>Review caching.</p>' })));
    const user = userEvent.setup();
    renderPage();
    await user.click(await screen.findByRole('tab', { name: 'Prep' }));
    const panel = screen.getByRole('tabpanel', { name: 'Prep' });
    expect(within(panel).getByRole('heading', { name: 'Study list' })).toBeInTheDocument();
    expect(within(panel).getByText('Review caching.')).toBeInTheDocument();
    expect(within(panel).queryAllByRole('button')).toHaveLength(0);
  });

  it('Prep_tab_says_so_when_there_is_no_document', async () => {
    mockFetch(q(() => detail()));
    const user = userEvent.setup();
    renderPage();
    await user.click(await screen.findByRole('tab', { name: 'Prep' }));
    expect(screen.getByText('No prep document yet.')).toBeInTheDocument();
  });
});
