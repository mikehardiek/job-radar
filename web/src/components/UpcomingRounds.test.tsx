import { describe, expect, it } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import UpcomingRounds from './UpcomingRounds';

const person = (id: number, name: string, role: string | null) => ({
  __typename: 'ContactView' as const, id, name, role, relationship: 'interviewer', email: null, linkedInUrl: null, note: null,
});
const row = (over: Record<string, unknown> = {}, round: Record<string, unknown> = {}) => ({
  company: 'Invented Labs',
  title: 'Platform Engineer',
  overdue: false,
  round: {
    id: 1, applicationId: 9, on: '2026-12-15', at: '14:00', kind: 'technical', format: 'video', lengthMinutes: 90,
    status: 'scheduled', title: null, outcome: null, with: [person(1, 'Dana Example', 'CTO'), person(2, 'Sam Sample', null)],
    ...round,
  },
  ...over,
});
const renderIt = (rows: ReturnType<typeof row>[]) =>
  render(
    <MemoryRouter>
      <UpcomingRounds rows={rows} />
    </MemoryRouter>,
  );

describe('UpcomingRounds', () => {
  it('Renders_nothing_for_an_empty_list', () => {
    const { container } = renderIt([]);
    expect(container).toBeEmptyDOMElement();
  });

  it('Shows_when_company_kind_length_format_and_people', () => {
    renderIt([row()]);
    const item = screen.getByRole('link', { name: /Invented Labs/ });
    expect(item).toHaveAttribute('href', '/applications/9');
    expect(item).toHaveTextContent('Tue 12/15 2:00 PM');
    expect(item).toHaveTextContent('Technical · 90 min video');
    expect(item).toHaveTextContent('with Dana Example (CTO), Sam Sample');
  });

  it('Marks_an_overdue_row_as_still_scheduled', () => {
    renderIt([row({ overdue: true }, { on: '2026-12-11', at: null, kind: 'hiring_manager', format: null, lengthMinutes: null, with: [] })]);
    const list = screen.getByRole('region', { name: 'Upcoming' });
    const link = within(list).getByRole('link');
    expect(link).toHaveTextContent('Fri 12/11');
    expect(link).toHaveTextContent('still scheduled');
    expect(link).toHaveTextContent('Hiring manager');
  });
});
