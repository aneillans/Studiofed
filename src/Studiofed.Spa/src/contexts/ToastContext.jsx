import { createContext, useCallback, useContext, useEffect, useState } from 'react';
import { Link } from 'react-router-dom';

const ToastContext = createContext(() => {});

let nextToastId = 0;

// Short messages over whichever page is open, so they outlive the page that asked for them.
export function ToastProvider({ children }) {
  const [toasts, setToasts] = useState([]);

  // text; to, a page to link to, and linkText for it; failed, which keeps it up until it's dismissed; ms, how long it stays otherwise.
  // A new message replaces the last one, except that failures stay beside it, each once.
  const showToast = useCallback(({ text, to = '', linkText = 'View', failed = false, ms = 8000 }) => {
    const toast = { id: nextToastId++, text, to, linkText, failed, ms };
    setToasts(current => [...current.filter(t => t.failed && t.text !== text), toast]);
  }, []);

  const dismiss = useCallback(id => setToasts(current => current.filter(t => t.id !== id)), []);

  const passing = toasts.find(t => !t.failed);
  useEffect(() => {
    if (!passing) return undefined;
    const timer = setTimeout(() => dismiss(passing.id), passing.ms);
    return () => clearTimeout(timer);
  }, [passing, dismiss]);

  return (
    <ToastContext.Provider value={showToast}>
      {children}
      <div className="toasts" role="status" aria-live="polite" aria-atomic="false">
        {toasts.map(toast => (
          <div key={toast.id} className={`toast${toast.failed ? ' is-failed' : ''}`}>
            <svg aria-hidden="true"><use href={toast.failed ? '#i-info' : '#i-check'} /></svg>
            <span>{toast.text}</span>
            {toast.to && <Link to={toast.to} onClick={() => dismiss(toast.id)}>{toast.linkText}</Link>}
            {toast.failed && <button className="btn btn--ghost btn--sm" type="button" onClick={() => dismiss(toast.id)}>Dismiss</button>}
          </div>
        ))}
      </div>
    </ToastContext.Provider>
  );
}

export function useToast() {
  return useContext(ToastContext);
}
