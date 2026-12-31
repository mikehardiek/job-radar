import { describe, expect, it } from 'vitest';
import {
  type BoardRow,
  daysWaiting,
  groupByOutcome,
  groupByStage,
  isOverdue,
  needsLook,
  shortDate,
} from './applicationBoard';

const today = '2026-12-11';

function row(over: Partial<BoardRow> = {}): BoardRow {
  return {
    id: 1,
    company: 'Test Co',
    title: 'Engineer',
    status: 'APPLIED',
    appliedOn: '2026-11-20',
    statusChangedOn: '2026-11-20',
    whereItStands: null,
    nextStep: null,
    deadOn: '2999-01-01',
    manualNeeded: false,
    ...over,
  };
}

describe('applicationBoard', () => {
  it('groupByStage_splits_in_motion_and_keeps_order', () => {
    const g = groupByStage(
      [row({ id: 1, status: 'OFFER' }), row({ id: 2, status: 'LEAD' }), row({ id: 3, status: 'OFFER' })],
      [row({ id: 4 })],
    );
    expect(g.OFFER.map((r) => r.id)).toEqual([1, 3]);
    expect(g.LEAD.map((r) => r.id)).toEqual([2]);
    expect(g.APPLIED.map((r) => r.id)).toEqual([4]);
    expect(g.INTERVIEWING).toEqual([]);
  });

  it('groupByOutcome_orders_and_drops_empty', () => {
    const g = groupByOutcome([row({ id: 1, status: 'WITHDRAWN' }), row({ id: 2, status: 'REJECTED' })]);
    expect(g.map((x) => x.status)).toEqual(['REJECTED', 'WITHDRAWN']);
  });

  it('groupByOutcome_puts_not_submitted_in_its_own_group_after_rejected', () => {
    const g = groupByOutcome([
      row({ id: 1, status: 'NO_RESPONSE' }),
      row({ id: 2, status: 'NOT_SUBMITTED' }),
      row({ id: 3, status: 'REJECTED' }),
    ]);
    expect(g.map((x) => x.status)).toEqual(['REJECTED', 'NOT_SUBMITTED', 'NO_RESPONSE']);
    expect(g[1].rows.map((r) => r.id)).toEqual([2]);
  });

  it('isOverdue_only_applied_with_dead_date_before_today', () => {
    expect(isOverdue(row({ deadOn: '2026-12-10' }), today)).toBe(true);
    expect(isOverdue(row({ deadOn: '2026-12-11' }), today)).toBe(false);
    expect(isOverdue(row({ deadOn: null }), today)).toBe(false);
    expect(isOverdue(row({ status: 'INTERVIEWING', deadOn: '2020-01-01' }), today)).toBe(false);
  });

  it('daysWaiting_from_applied_else_dead_date', () => {
    expect(daysWaiting(row({ appliedOn: '2026-11-17' }), today)).toBe(24);
    expect(daysWaiting(row({ appliedOn: null, deadOn: '2026-12-01' }), today)).toBe(10);
  });

  it('needsLook_overdue_or_manual', () => {
    expect(needsLook(row({ deadOn: '2999-01-01', manualNeeded: true }), today)).toBe(true);
    expect(needsLook(row({ deadOn: '2020-01-01' }), today)).toBe(true);
    expect(needsLook(row({ deadOn: '2999-01-01' }), today)).toBe(false);
  });

  it('shortDate_adds_year_only_when_different', () => {
    expect(shortDate('2026-12-03', today)).toBe('Dec 3');
    expect(shortDate('2025-12-03', today)).toBe('Dec 3, 2025');
  });
});
