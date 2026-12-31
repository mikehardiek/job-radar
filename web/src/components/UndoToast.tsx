interface Props {
  text: string;
  /** Present only while there is something to undo. */
  onUndo?: () => void;
  undoing?: boolean;
  onDismiss: () => void;
}

export default function UndoToast({ text, onUndo, undoing, onDismiss }: Props) {
  return (
    <div className="toast" role="status">
      <span className="toast-text">{text}</span>
      {onUndo && (
        <button type="button" disabled={undoing} onClick={onUndo}>
          Undo
        </button>
      )}
      <button type="button" className="link-button" onClick={onDismiss}>
        Dismiss
      </button>
    </div>
  );
}
