import { describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import JobView from './JobView';
import { job } from '../test/jobFixtures';

function fakeActions(run: (...args: unknown[]) => Promise<void>) {
  return { hidden: new Set<number>(), pending: new Set<number>(), run: vi.fn(run), undo: undefined, undoing: false, toast: null, error: null, dismiss: () => undefined };
}

describe('JobView', () => {
  it('JobView_calls_onAction_before_running_the_action', async () => {
    const order: string[] = [];
    const actions = fakeActions(async () => {
      order.push('run');
    });
    render(
      <MemoryRouter>
        <JobView job={job() as never} actions={actions as never} sameCompany={() => [8, 9]} onAction={(k) => order.push(`action:${k}`)} />
      </MemoryRouter>,
    );
    await userEvent.click(screen.getByRole('button', { name: 'Pass, never show this company' }));
    expect(order).toEqual(['action:passCompany', 'run']);
    expect(actions.run).toHaveBeenCalledWith(7, 'passCompany', [8, 9]);
  });

  it('JobView_shows_pay_in_the_pay_style', () => {
    render(
      <MemoryRouter>
        <JobView job={job('NEW', null, null, { pay: '$150k to $170k' }) as never} actions={fakeActions(async () => undefined) as never} />
      </MemoryRouter>,
    );
    expect(screen.getByText('$150k to $170k')).toHaveClass('job-pay');
  });

  it('JobView_heading_level_can_be_two', () => {
    render(
      <MemoryRouter>
        <JobView job={job() as never} actions={fakeActions(async () => undefined) as never} headingLevel={2} />
      </MemoryRouter>,
    );
    expect(screen.getByRole('heading', { level: 2, name: /Backend Engineer/ })).toBeInTheDocument();
  });
});
