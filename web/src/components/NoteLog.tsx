export interface Note {
  id: number;
  on: string;
  text: string;
}

/** The application's notes, newest first. They are added and edited through Claude's connector. */
export default function NoteLog({ notes }: { notes: Note[] }) {
  const newestFirst = [...notes].sort((a, b) => (a.on === b.on ? b.id - a.id : a.on < b.on ? 1 : -1));
  return (
    <div className="notes">
      {newestFirst.length === 0 && <p className="empty">No notes yet.</p>}
      <ul className="plain-list">
        {newestFirst.map((n) => (
          <li key={n.id} data-testid="note-item" className="note-item">
            <span className="note-date">{n.on}</span>
            <p className="note-text">{n.text}</p>
          </li>
        ))}
      </ul>
    </div>
  );
}
