import { formatRoundWhen, peopleText, roundLine, words, type Person, type RoundLike } from '../roundText';

export interface RoundLikeDetail {
  summary: RoundLike & { id: number; on: string; at?: string | null; status: string; outcome?: string | null; with: Person[] };
  prepNotes?: string | null;
  questionsAsked?: string | null;
  wentWell?: string | null;
  weakSpots?: string | null;
  read?: string | null;
}

const afterRound: { key: 'questionsAsked' | 'wentWell' | 'weakSpots' | 'read'; label: string }[] = [
  { key: 'questionsAsked', label: 'Questions asked' },
  { key: 'wentWell', label: 'Went well' },
  { key: 'weakSpots', label: 'Weak spots' },
  { key: 'read', label: 'My read' },
];

function Round({ round }: { round: RoundLikeDetail }) {
  const s = round.summary;
  const parts = [
    ...(round.prepNotes ? [{ key: 'prepNotes', label: 'Prep notes', text: round.prepNotes }] : []),
    ...afterRound.filter((a) => round[a.key]).map((a) => ({ key: a.key, label: a.label, text: round[a.key] as string })),
  ];
  return (
    <li className={s.status === 'cancelled' ? 'round-item round-cancelled' : 'round-item'}>
      <p className="round-head">
        <strong>{formatRoundWhen(s.on, s.at)}</strong> <span>{roundLine(s)}</span>
      </p>
      <p className="muted">
        {[words(s.status), s.outcome ? words(s.outcome) : null].filter(Boolean).join(' | ')}
        {s.with.length > 0 && ` | with ${peopleText(s.with)}`}
      </p>
      {parts.length > 0 && (
        <details className="round-text">
          <summary>Notes</summary>
          {parts.map((p) => (
            <div key={p.key}>
              <h3>{p.label}</h3>
              <p className="posting-text">{p.text}</p>
            </div>
          ))}
        </details>
      )}
    </li>
  );
}

/** The rounds, soonest first. View only; after-round text opens in a native disclosure. */
export default function RoundList({ rounds }: { rounds: RoundLikeDetail[] }) {
  if (rounds.length === 0) return <p className="empty">No interview rounds yet.</p>;
  const sorted = [...rounds].sort((a, b) =>
    `${a.summary.on} ${a.summary.at ?? ''}`.localeCompare(`${b.summary.on} ${b.summary.at ?? ''}`),
  );
  return (
    <ul className="round-list" aria-label="Rounds">
      {sorted.map((r) => (
        <Round key={r.summary.id} round={r} />
      ))}
    </ul>
  );
}
