import { describe, expect, it } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import RoundList from './RoundList';

const summary = (id: number, on: string, over: Record<string, unknown> = {}) => ({
  id, applicationId: 9, on, at: '10:00', kind: 'technical', format: 'video', lengthMinutes: 60, status: 'scheduled',
  title: null, outcome: null, with: [], ...over,
});
const round = (s: ReturnType<typeof summary>, over: Record<string, unknown> = {}) => ({
  summary: s, prepNotes: null, questionsAsked: null, wentWell: null, weakSpots: null, read: null, ...over,
});

describe('RoundList', () => {
  it('Lists_rounds_soonest_first', () => {
    render(<RoundList rounds={[round(summary(2, '2026-12-20')), round(summary(1, '2026-12-15'))]} />);
    const items = screen.getAllByRole('listitem');
    expect(items[0]).toHaveTextContent('Tue 12/15');
    expect(items[1]).toHaveTextContent('Sun 12/20');
  });

  it('Puts_after_round_text_in_a_native_disclosure_with_no_controls', () => {
    const { container } = render(
      <RoundList rounds={[round(summary(1, '2026-12-15', { status: 'done', outcome: 'moving_on' }), { questionsAsked: 'Asked about caching.', weakSpots: 'Slow on SQL.' })]} />,
    );
    const details = container.querySelector('details')!;
    expect(within(details).getByText('Asked about caching.')).toBeInTheDocument();
    expect(within(details).getByText('Slow on SQL.')).toBeInTheDocument();
    expect(screen.getByText(/moving on/i)).toBeInTheDocument();
    expect(container.querySelector('input, textarea, button, form, select')).toBeNull();
  });

  it('Shows_nothing_extra_when_a_round_has_no_text', () => {
    const { container } = render(<RoundList rounds={[round(summary(1, '2026-12-15'))]} />);
    expect(container.querySelector('details')).toBeNull();
  });
});
