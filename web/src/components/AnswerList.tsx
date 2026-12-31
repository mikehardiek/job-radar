export interface Answer {
  id: number;
  position: number;
  question: string;
  answer: string;
}

/** The form questions and answers, in their saved order. They are added and edited through Claude's connector. */
export default function AnswerList({ answers }: { answers: Answer[] }) {
  const sorted = [...answers].sort((a, b) => a.position - b.position || a.id - b.id);
  return (
    <div className="answers">
      {sorted.length === 0 && <p className="empty">No form questions saved.</p>}
      <ol className="plain-list">
        {sorted.map((a) => (
          <li key={a.id} data-testid="answer-item" className="answer-item">
            <p className="answer-question">{a.question}</p>
            <p className="answer-text">{a.answer}</p>
          </li>
        ))}
      </ol>
    </div>
  );
}
