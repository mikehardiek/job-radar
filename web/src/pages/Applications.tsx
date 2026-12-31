import { useState } from 'react';
import { Link } from 'react-router';
import { useQuery } from '@apollo/client/react';
import { graphql } from '../gql';
import { useRefreshOnReturn } from '../useRefreshOnReturn';
import { statusLabels } from '../applicationStatus';
import { todayIso } from '../draft';
import UpcomingRounds from '../components/UpcomingRounds';
import {
  type BoardRow,
  type Stage,
  COLUMN_CAP,
  daysWaiting,
  groupByOutcome,
  groupByStage,
  isOverdue,
  needsLook,
  shortDate,
  stages,
} from '../applicationBoard';

const ApplicationsQuery = graphql(`
  query ApplicationsList {
    applications {
      inMotion {
        ...RowFields
      }
      pending {
        ...RowFields
      }
      concluded {
        ...RowFields
      }
    }
  }

  fragment RowFields on ApplicationSummary {
    id
    company
    title
    status
    appliedOn
    statusChangedOn
    resumeVariant
    whereItStands
    nextStep
    deadOn
    manualNeeded
  }
`);

const UpcomingQuery = graphql(`
  query UpcomingRoundsList {
    upcomingRounds {
      company
      title
      overdue
      round {
        ...RoundSummaryFields
      }
    }
  }
`);

const stageClass: Record<Stage, string> = {
  LEAD: 'st-lead',
  APPLIED: 'st-applied',
  INTERVIEWING: 'st-interviewing',
  OFFER: 'st-offer',
};

function DateText({ iso, today }: { iso: string; today: string }) {
  return <time dateTime={iso}>{shortDate(iso, today)}</time>;
}

/** The meta row: what kind of date this is on the left, the date on the right. */
function CardMeta({ row, today }: { row: BoardRow; today: string }) {
  if (isOverdue(row, today)) {
    return (
      <span className="card-meta">
        <span className="warning">{`No reply · ${daysWaiting(row, today)} days`}</span>
        {row.appliedOn && <DateText iso={row.appliedOn} today={today} />}
      </span>
    );
  }
  if (row.status === 'APPLIED') {
    return (
      <span className="card-meta">
        <span>
          {row.deadOn && (
            <>
              dead <DateText iso={row.deadOn} today={today} />
            </>
          )}
        </span>
        {row.appliedOn && (
          <span>
            Applied <DateText iso={row.appliedOn} today={today} />
          </span>
        )}
      </span>
    );
  }
  const label = row.status === 'LEAD' ? 'Contacted' : 'Since';
  return (
    <span className="card-meta">
      {row.statusChangedOn && (
        <span>
          {label} <DateText iso={row.statusChangedOn} today={today} />
        </span>
      )}
    </span>
  );
}

function Card({ row, today }: { row: BoardRow; today: string }) {
  const overdue = isOverdue(row, today);
  return (
    <Link to={`/applications/${row.id}`} className={overdue ? 'card overdue' : 'card'}>
      <span className="card-top">
        <span className="card-company">{row.company}</span>
        {row.manualNeeded && <span className="tag tag-warn">details needed</span>}
      </span>
      <span className="card-role">{row.title}</span>
      {row.nextStep && <span className="card-next">{`→ ${row.nextStep}`}</span>}
      {row.whereItStands && (
        <span className="card-where" title={row.whereItStands}>
          {row.whereItStands}
        </span>
      )}
      <CardMeta row={row} today={today} />
    </Link>
  );
}

function Column({ stage, rows, today }: { stage: Stage; rows: BoardRow[]; today: string }) {
  const [expanded, setExpanded] = useState(false);
  const shown = expanded ? rows : rows.slice(0, COLUMN_CAP);
  const hidden = rows.length - shown.length;
  const headingId = `col-${stage}`;
  return (
    <section className={`board-col ${stageClass[stage]}`} data-stage={stage} aria-labelledby={headingId}>
      <h2 id={headingId} className="board-col-head">
        <span className="dot" aria-hidden="true" />
        {statusLabels[stage]} <span className="count">{rows.length}</span>
      </h2>
      {rows.length === 0 ? (
        <p className="empty">Nothing here.</p>
      ) : (
        <ul className="card-list">
          {shown.map((r) => (
            <li key={r.id}>
              <Card row={r} today={today} />
            </li>
          ))}
        </ul>
      )}
      {hidden > 0 && (
        <button type="button" className="more link-button" onClick={() => setExpanded(true)}>
          {`+ ${hidden} more`}
        </button>
      )}
    </section>
  );
}

const TAB_KEY = 'jr.board.tab';

/** Phone tab text: short enough that all four tabs fit a 360px screen. */
const tabLabel: Record<Stage, string> = { LEAD: 'Lead', APPLIED: 'Applied', INTERVIEWING: 'Interview', OFFER: 'Offer' };

function storedTab(): Stage | null {
  try {
    const v = sessionStorage.getItem(TAB_KEY);
    return v && (stages as readonly string[]).includes(v) ? (v as Stage) : null;
  } catch {
    return null;
  }
}

function storeTab(stage: Stage) {
  try {
    sessionStorage.setItem(TAB_KEY, stage);
  } catch {
    // Storage unavailable: the pick lasts until the page is left.
  }
}

function Concluded({ rows, today }: { rows: BoardRow[]; today: string }) {
  return (
    <section id="concluded" className="concluded" aria-labelledby="concluded-head">
      <h2 id="concluded-head">Concluded</h2>
      {rows.length === 0 && <p className="empty">Nothing here.</p>}
      {groupByOutcome(rows).map((g) => (
        <div key={g.status} className="outcome">
          <h3>
            {statusLabels[g.status]} <span className="count">{g.rows.length}</span>
          </h3>
          <ul className="outcome-list">
            {g.rows.map((r) => (
              <li key={r.id}>
                <Link to={`/applications/${r.id}`}>{r.company}</Link>
                <span className="card-role">{r.title}</span>
                {r.statusChangedOn && <DateText iso={r.statusChangedOn} today={today} />}
              </li>
            ))}
          </ul>
        </div>
      ))}
    </section>
  );
}

export default function Applications() {
  const { data, loading, error, refetch } = useQuery(ApplicationsQuery, { fetchPolicy: 'network-only' });
  const upcoming = useQuery(UpcomingQuery, { fetchPolicy: 'network-only' });
  useRefreshOnReturn(() => {
    void upcoming.refetch().catch(() => undefined);
    return refetch();
  });
  const today = todayIso();
  const [picked, setPicked] = useState<Stage | null>(storedTab);
  const [showConcluded, setShowConcluded] = useState(false);

  const sections = data?.applications;
  const byStage = sections ? groupByStage(sections.inMotion, sections.pending) : null;
  const active = sections ? sections.inMotion.length + sections.pending.length : 0;
  const needs = sections ? [...sections.inMotion, ...sections.pending].filter((r) => needsLook(r, today)).length : 0;
  const selected: Stage = picked ?? (byStage && stages.find((s) => byStage[s].length > 0)) ?? 'LEAD';
  const pick = (stage: Stage) => {
    setPicked(stage);
    storeTab(stage);
  };

  return (
    <main className="page page-full">
      <div className="page-head board-head">
        <div>
          <h1>Applications</h1>
          {sections && <p className="subtitle">{`${active} active${needs > 0 ? ` · ${needs} need a look` : ''}`}</p>}
        </div>
        <div className="head-actions">
          {sections && (
            <button
              type="button"
              className="secondary"
              aria-expanded={showConcluded}
              aria-controls="concluded"
              onClick={() => setShowConcluded((v) => !v)}
            >
              {`Concluded (${sections.concluded.length})`}
            </button>
          )}
        </div>
      </div>
      {error && (
        <p role="alert" className="error">
          Could not load the applications. Try again.
        </p>
      )}
      {loading && !data && <p>Loading</p>}
      {upcoming.error && !upcoming.data && (
        <p role="alert" className="error">
          Could not load upcoming interviews.
        </p>
      )}
      {upcoming.data && <UpcomingRounds rows={upcoming.data.upcomingRounds} />}
      {byStage && (
        <div role="tablist" className="board-tabs" aria-label="Stage">
          {stages.map((s) => (
            <button
              key={s}
              type="button"
              role="tab"
              aria-selected={selected === s}
              className={selected === s ? 'board-tab board-tab-on' : 'board-tab'}
              aria-label={`${statusLabels[s]} ${byStage[s].length}`}
              onClick={() => pick(s)}
            >
              <span className="board-tab-label">{tabLabel[s]}</span>
              <span className="board-tab-count">{byStage[s].length}</span>
            </button>
          ))}
        </div>
      )}
      {byStage && (
        <div className="board" data-selected={selected}>
          {stages.map((s) => (
            <Column key={s} stage={s} rows={byStage[s]} today={today} />
          ))}
        </div>
      )}
      {sections && showConcluded && <Concluded rows={sections.concluded} today={today} />}
    </main>
  );
}
