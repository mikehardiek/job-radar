import { Link } from 'react-router';
import { formatRoundWhen, peopleText, roundLine, type Person, type RoundLike } from '../roundText';

export interface UpcomingRow {
  company: string;
  title: string;
  overdue: boolean;
  round: RoundLike & { id: number; applicationId: number; on: string; at?: string | null; with: Person[] };
}

/** Scheduled rounds in the next days plus overdue ones, each linking to its application. Nothing when there are none. */
export default function UpcomingRounds({ rows }: { rows: UpcomingRow[] }) {
  if (rows.length === 0) return null;
  return (
    <section className="upcoming" aria-labelledby="upcoming-head">
      <h2 id="upcoming-head">Upcoming</h2>
      <ul className="upcoming-list">
        {rows.map((r) => (
          <li key={r.round.id}>
            <Link to={`/applications/${r.round.applicationId}`} className={r.overdue ? 'upcoming-row overdue' : 'upcoming-row'}>
              <span className="upcoming-when">
                {r.overdue && <span aria-hidden="true">⚠ </span>}
                {formatRoundWhen(r.round.on, r.round.at)}
              </span>
              <span className="upcoming-company">{r.company}</span>
              <span className="upcoming-what">
                {roundLine(r.round)}
                {r.overdue && <span className="warning">{' · still scheduled'}</span>}
              </span>
              {r.round.with.length > 0 && <span className="upcoming-with">{`with ${peopleText(r.round.with)}`}</span>}
            </Link>
          </li>
        ))}
      </ul>
    </section>
  );
}
