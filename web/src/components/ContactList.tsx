import { safeHref } from '../applicationStatus';
import { words } from '../roundText';

export interface ContactLike {
  id: number;
  name: string;
  role?: string | null;
  relationship: string;
  email?: string | null;
  linkedInUrl?: string | null;
  note?: string | null;
}

/** The people on this application: name, role, how they relate, and safe links. View only. */
export default function ContactList({ contacts }: { contacts: ContactLike[] }) {
  if (contacts.length === 0) return <p className="empty">No contacts yet.</p>;
  return (
    <ul className="contact-list" aria-label="Contacts">
      {contacts.map((c) => {
        const linkedIn = safeHref(c.linkedInUrl);
        return (
          <li key={c.id} className="contact-item">
            <strong>{c.name}</strong>
            <span className="muted">{[c.role, words(c.relationship)].filter(Boolean).join(' | ')}</span>
            {c.email && <a href={`mailto:${c.email}`}>{c.email}</a>}
            {linkedIn && (
              <a href={linkedIn} target="_blank" rel="noopener noreferrer">
                LinkedIn
              </a>
            )}
            {c.note && <span className="posting-text">{c.note}</span>}
          </li>
        );
      })}
    </ul>
  );
}
