import type { ApplicationStatus } from './gql/graphql';

/** The board's columns, in display order. */
export type Stage = 'LEAD' | 'APPLIED' | 'INTERVIEWING' | 'OFFER';
export const stages: readonly Stage[] = ['LEAD', 'APPLIED', 'INTERVIEWING', 'OFFER'];

/** Concluded groups, in display order. */
export const outcomes: readonly ApplicationStatus[] = ['REJECTED', 'NOT_SUBMITTED', 'NO_RESPONSE', 'JOB_FILLED', 'WITHDRAWN'];

/** Cards a column shows before "+ N more". */
export const COLUMN_CAP = 8;

export interface BoardRow {
  id: number;
  company: string;
  title: string;
  status: ApplicationStatus;
  appliedOn?: string | null;
  statusChangedOn?: string | null;
  whereItStands?: string | null;
  nextStep?: string | null;
  deadOn?: string | null;
  manualNeeded: boolean;
}

/** Splits the server's In motion and Pending lists into the four columns, keeping the server's order in each. */
export function groupByStage(inMotion: BoardRow[], pending: BoardRow[]): Record<Stage, BoardRow[]> {
  const out: Record<Stage, BoardRow[]> = { LEAD: [], APPLIED: [], INTERVIEWING: [], OFFER: [] };
  for (const r of [...inMotion, ...pending]) {
    if ((stages as readonly string[]).includes(r.status)) out[r.status as Stage].push(r);
  }
  return out;
}

/** Concluded rows grouped by outcome, in `outcomes` order; empty groups are left out. */
export function groupByOutcome(concluded: BoardRow[]): { status: ApplicationStatus; rows: BoardRow[] }[] {
  return outcomes
    .map((status) => ({ status, rows: concluded.filter((r) => r.status === status) }))
    .filter((g) => g.rows.length > 0);
}

/** An Applied row whose dead date is before today (both YYYY-MM-DD). */
export function isOverdue(row: BoardRow, today: string): boolean {
  return row.status === 'APPLIED' && !!row.deadOn && row.deadOn < today;
}

function dayNumber(iso: string): number {
  const [y, m, d] = iso.split('-').map(Number);
  return Date.UTC(y, m - 1, d) / 86_400_000;
}

/** Whole days from the applied date (or the dead date when there is none) to today. */
export function daysWaiting(row: BoardRow, today: string): number {
  const from = row.appliedOn ?? row.deadOn;
  return from ? Math.max(0, dayNumber(today) - dayNumber(from)) : 0;
}

export function needsLook(row: BoardRow, today: string): boolean {
  return isOverdue(row, today) || row.manualNeeded;
}

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

/** "Dec 3", or "Dec 3, 2025" when the year is not today's. */
export function shortDate(iso: string, today: string): string {
  const [y, m, d] = iso.split('-').map(Number);
  const text = `${MONTHS[m - 1]} ${d}`;
  return iso.slice(0, 4) === today.slice(0, 4) ? text : `${text}, ${y}`;
}
