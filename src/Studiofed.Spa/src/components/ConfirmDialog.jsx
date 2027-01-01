import { useId, useLayoutEffect, useRef } from 'react';

// Asks before something that can't be undone or that matters. Mount it to open it. Focus starts on Cancel, so Enter and
// Escape both back out; confirming takes a deliberate move.
export function ConfirmDialog({ title, confirmLabel, cancelLabel = 'Cancel', onConfirm, onCancel, children }) {
  const dialog = useRef(null);
  const cancel = useRef(null);
  const titleId = useId();
  const bodyId = useId();

  useLayoutEffect(() => {
    const element = dialog.current;
    element.showModal();
    cancel.current.focus();
    // Closing gives focus back to where it was, but only while the dialog is still in the page: hence the layout effect.
    return () => element.close();
  }, []);

  return (
    <dialog
      ref={dialog}
      className="confirm-dialog"
      aria-labelledby={titleId}
      aria-describedby={bodyId}
      onCancel={e => { e.preventDefault(); onCancel(); }}
      // Browsers close it regardless on a second Escape.
      onClose={() => { if (!dialog.current?.open) onCancel(); }}
    >
      <h2 id={titleId}>{title}</h2>
      <div id={bodyId} className="confirm-dialog__body">{children}</div>
      <div className="confirm-dialog__actions">
        <button ref={cancel} className="btn" type="button" onClick={onCancel}>{cancelLabel}</button>
        <button className="btn btn--danger" type="button" onClick={onConfirm}>{confirmLabel}</button>
      </div>
    </dialog>
  );
}
