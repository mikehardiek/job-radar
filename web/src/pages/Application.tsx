import { useState } from 'react';
import { Link, useParams } from 'react-router';
import { useQuery } from '@apollo/client/react';
import { graphql } from '../gql';
import AnswerList from '../components/AnswerList';
import FileList from '../components/FileList';
import NoteLog from '../components/NoteLog';
import ContactList from '../components/ContactList';
import RoundList from '../components/RoundList';
import { safeHref, sectionOf, statusLabels } from '../applicationStatus';
import { useRefreshOnReturn } from '../useRefreshOnReturn';

// View only: every change to an application (status, details, notes, answers, files, posting text, delete) is made
// through Claude's connector. This page shows what is stored.

const ApplicationQuery = graphql(`
  query ApplicationPage($id: Long!) {
    application(id: $id) {
      summary {
        id
        jobId
        company
        title
        status
        appliedOn
        statusChangedOn
        resumeVariant
        whereItStands
        comp
        nextStep
        deadOn
        manualNeeded
        source
      }
      url
      legacyNotes
      repostedOn
      posting {
        id
        title
        company
        location
        paySummary
        url
        applyUrl
        descriptionHtml
        descriptionText
        capturedAt
        source
      }
      files {
        id
        kind
        fileName
        sizeBytes
        uploadedAt
      }
      answers {
        id
        position
        question
        answer
      }
      notes {
        id
        on
        text
      }
      contacts {
        id
        name
        role
        relationship
        email
        linkedInUrl
        note
      }
      rounds {
        summary {
          ...RoundSummaryFields
        }
        prepNotes
        questionsAsked
        wentWell
        weakSpots
        read
      }
      prepHtml
    }
  }
`);
type Tab = 'posting' | 'sent' | 'notes' | 'interviews' | 'prep';
const tabs: { id: Tab; label: string }[] = [
  { id: 'posting', label: 'Posting' },
  { id: 'sent', label: 'What I sent' },
  { id: 'notes', label: 'Notes' },
  { id: 'interviews', label: 'Interviews' },
  { id: 'prep', label: 'Prep' },
];

export default function Application() {
  const { id } = useParams();
  const appId = Number(id);
  const valid = Number.isSafeInteger(appId) && appId > 0;
  const { data, loading, error, refetch } = useQuery(ApplicationQuery, {
    variables: { id: appId },
    skip: !valid,
    fetchPolicy: 'network-only',
  });
  useRefreshOnReturn(() => (valid ? refetch() : Promise.resolve()));
  const [tab, setTab] = useState<Tab>('posting');
  const app = data?.application;

  if (!valid || (data && !app)) {
    return (
      <main className="page page-wide">
        <p>That application was not found.</p>
        <Link to="/applications">Back to the applications</Link>
      </main>
    );
  }
  // A failed refresh keeps the page that is already loaded (the part that refreshed says so).
  if (error && !app) {
    return (
      <main className="page page-wide">
        <p role="alert" className="error">
          Could not load this application. Try again.
        </p>
      </main>
    );
  }
  if (!app) {
    return (
      <main className="page page-wide">
        <p>{loading ? 'Loading' : ''}</p>
      </main>
    );
  }

  const s = app.summary;
  const details = [
    { label: 'Where it stands', value: s.whereItStands },
    { label: 'Comp', value: s.comp },
    { label: 'Next step', value: s.nextStep },
    { label: 'Resume variant', value: s.resumeVariant },
  ].filter((d): d is { label: string; value: string } => Boolean(d.value?.trim()));
  const postingUrl = safeHref(app.posting?.url ?? app.url);
  const applyUrl = safeHref(app.posting?.applyUrl);
  return (
    <main className="page page-wide application">
      <p>
        <Link to="/applications">Back to the applications</Link>
      </p>
      <h1>{s.title}</h1>
      <p className="job-meta">
        {s.company}
        {s.appliedOn && ` | Applied ${s.appliedOn}`}
        {s.resumeVariant && ` | Resume ${s.resumeVariant}`}
      </p>
      {app.repostedOn && <p className="reposted">Reposted on {app.repostedOn}</p>}
      {s.manualNeeded && <p className="tag">details needed</p>}

      <section aria-label="Status bar" className="status-bar">
        <p>
          <strong>{statusLabels[s.status]}</strong> <span className="muted">{sectionOf(s.status)}</span>
          {s.statusChangedOn && (
            <span className="muted">
              {s.status === 'LEAD' ? ' | Contacted ' : ' | since '}
              {s.statusChangedOn}
            </span>
          )}
          {s.status === 'APPLIED' && s.deadOn && <span className="muted"> | dead on {s.deadOn}</span>}
        </p>
      </section>

      {details.length > 0 && (
        <section aria-label="Details">
          <dl className="facts">
            {details.map((d) => (
              <div key={d.label}>
                <dt>{d.label}</dt>
                <dd>{d.value}</dd>
              </div>
            ))}
          </dl>
        </section>
      )}

      <div role="tablist" className="tabs">
        {tabs.map((t) => (
          <button
            key={t.id}
            type="button"
            role="tab"
            aria-selected={tab === t.id}
            className={tab === t.id ? 'tab tab-on' : 'tab'}
            onClick={() => setTab(t.id)}
          >
            {t.label}
          </button>
        ))}
      </div>

      {tab === 'posting' && (
        <section role="tabpanel" aria-label="Posting">
          {app.posting ? (
            <>
              <p className="muted">
                Copy taken {app.posting.capturedAt.slice(0, 10)}
                {app.posting.location && ` | ${app.posting.location}`}
                {app.posting.paySummary && ` | ${app.posting.paySummary}`}
              </p>
              <div className="job-actions">
                {postingUrl && (
                  <a className="button" href={postingUrl} target="_blank" rel="noopener noreferrer">
                    Open the posting
                  </a>
                )}
                {applyUrl && (
                  <a className="button secondary" href={applyUrl} target="_blank" rel="noopener noreferrer">
                    Open the apply page
                  </a>
                )}
              </div>
              {app.posting.descriptionHtml ? (
                // The server sanitizes this field (allow-list, no attributes); it is the only HTML rendered.
                <div className="posting" dangerouslySetInnerHTML={{ __html: app.posting.descriptionHtml }} />
              ) : (
                <div className="posting posting-text">{app.posting.descriptionText}</div>
              )}
            </>
          ) : (
            <p className="empty">No posting copy was kept for this application.</p>
          )}
        </section>
      )}
      {tab === 'sent' && (
        <section role="tabpanel" aria-label="What I sent">
          <h2>Files</h2>
          <FileList applicationId={appId} files={app.files} />
          <h2>Form questions and answers</h2>
          <AnswerList answers={app.answers} />
        </section>
      )}
      {tab === 'notes' && (
        <section role="tabpanel" aria-label="Notes">
          <NoteLog notes={app.notes} />
          {app.legacyNotes && (
            <>
              <h2>Earlier notes</h2>
              <p className="posting-text">{app.legacyNotes}</p>
            </>
          )}
        </section>
      )}
      {tab === 'interviews' && (
        <section role="tabpanel" aria-label="Interviews">
          <h2>Rounds</h2>
          <RoundList rounds={app.rounds} />
          <h2>Contacts</h2>
          <ContactList contacts={app.contacts} />
        </section>
      )}
      {tab === 'prep' && (
        <section role="tabpanel" aria-label="Prep">
          {app.prepHtml ? (
            // Sanitized on the server like the posting (allow-list, no attributes, links safe).
            <div className="posting prep" dangerouslySetInnerHTML={{ __html: app.prepHtml }} />
          ) : (
            <p className="empty">No prep document yet.</p>
          )}
        </section>
      )}
    </main>
  );
}
