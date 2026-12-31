import { graphql } from './gql';

/** The round fields every view shows (queries spread it as ...RoundSummaryFields); "with" carries the contacts. */
export const RoundSummaryFields = graphql(`
  fragment RoundSummaryFields on RoundSummary {
    id
    applicationId
    on
    at
    kind
    format
    lengthMinutes
    status
    title
    outcome
    with {
      id
      name
      role
      relationship
      email
      linkedInUrl
      note
    }
  }
`);

export interface Person {
  id: number;
  name: string;
  role?: string | null;
}

export interface RoundLike {
  kind: string;
  format?: string | null;
  lengthMinutes?: number | null;
  title?: string | null;
}

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];

/** "Tue 12/15 2:00 PM" or "Tue 12/15": the stored local date and time as written, no zone. */
export function formatRoundWhen(on: string, at: string | null | undefined): string {
  const [y, m, d] = on.split('-').map(Number);
  // Local noon, so the weekday cannot slip across a day boundary.
  const day = `${WEEKDAYS[new Date(y, m - 1, d, 12).getDay()]} ${m}/${d}`;
  if (!at) return day;
  const [h, min] = at.split(':').map(Number);
  const hour = h % 12 === 0 ? 12 : h % 12;
  return `${day} ${hour}:${String(min).padStart(2, '0')} ${h < 12 ? 'AM' : 'PM'}`;
}

/** "recruiter_screen" becomes "Recruiter screen". */
export function words(value: string): string {
  const text = value.replace(/_/g, ' ');
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** "Technical · 90 min video"; a title replaces the kind. */
export function roundLine(r: RoundLike): string {
  const what = r.title?.trim() || words(r.kind);
  const how = [r.lengthMinutes ? `${r.lengthMinutes} min` : null, r.format ?? null].filter(Boolean).join(' ');
  return how ? `${what} · ${how}` : what;
}

/** "Dana Example (CTO), Sam Sample". */
export function peopleText(people: Person[]): string {
  return people.map((p) => (p.role ? `${p.name} (${p.role})` : p.name)).join(', ');
}
