// Shown when a change was saved but the panel's details couldn't be loaded again. onRefresh tries once more, without
// reloading the page: the panel may be showing something that is only shown once. busy is the panel's own, so a refresh
// and a change never run together and the older answer can't arrive last.
export function StaleNotice({ busy, onRefresh }) {
  return (
    <div className="auth-message stale-notice" role="status">
      <span>Your change was saved, but the details below couldn’t be refreshed.</span>
      <button className="btn btn--sm" type="button" disabled={busy} onClick={onRefresh}>{busy ? 'Please wait…' : 'Refresh'}</button>
    </div>
  );
}
