import { useMemo, useState } from 'react';

const SHOWN = 200;
const SEVERITY_LABELS = { suspend: 'Suspend', silence: 'Limit', noop: 'None' };
const count = (n, one, many = `${one}s`) => `${n.toLocaleString()} ${n === 1 ? one : many}`;

function listed(domains) {
  return `${domains.slice(0, 10).join(', ')}${domains.length > 10 ? ` and ${(domains.length - 10).toLocaleString()} more` : ''}`;
}

// Choosing a file only reads it. The blocks it would add are shown first, and the ticked ones imported on confirming.
// As on Mastodon, servers people here have follows with start unticked.
export function DomainBlockImport({ ops, onImported, onError }) {
  const [list, setList] = useState(null);
  const [chosen, setChosen] = useState(() => new Set());
  const [shown, setShown] = useState(SHOWN);
  const [busy, setBusy] = useState(false);

  const summary = useMemo(() => {
    const blocks = (list?.blocks ?? []).filter(b => chosen.has(b.domain));
    const suspends = blocks.filter(b => b.severity === 'suspend');
    return { total: blocks.length, suspends: suspends.length };
  }, [list, chosen]);

  async function read(e) {
    const file = e.target.files?.[0];
    e.target.value = '';
    if (!file) return;
    setBusy(true);
    setList(null);
    onError('');
    try {
      const csv = await file.text();
      const preview = await ops('/moderation/blocked-domains/import/preview', { method: 'POST', body: { csv, fileName: file.name } });
      setList({ ...preview, csv, fileName: file.name });
      setChosen(new Set(preview.blocks.filter(b => b.followers + b.following === 0).map(b => b.domain)));
      setShown(SHOWN);
    } catch (err) {
      onError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function apply() {
    setBusy(true);
    onError('');
    try {
      const result = await ops('/moderation/blocked-domains/import', { method: 'POST', body: { csv: list.csv, fileName: list.fileName, domains: [...chosen] } });
      setList(null);
      const skipped = result.existing.length;
      onImported(`Imported ${count(result.imported, 'block')} from ${list.fileName}.${skipped > 0 ? ` Skipped ${count(skipped, 'domain')} that another block already covers.` : ''}`);
    } catch (err) {
      onError(err.message);
    } finally {
      setBusy(false);
    }
  }

  function toggle(domain) {
    setChosen(current => {
      const next = new Set(current);
      if (!next.delete(domain)) next.add(domain);
      return next;
    });
  }

  const blocks = list?.blocks ?? [];
  const all = blocks.length > 0 && chosen.size === blocks.length;

  return (
    <div className="admin-block-import">
      <div className="field">
        <label htmlFor="block-import">Import a block list</label>
        <input id="block-import" className="input" type="file" accept=".csv,.txt,text/csv,text/plain" disabled={busy} onChange={read} />
        <span className="field-hint">
          A CSV exported from Mastodon (#domain, #severity, #reject_media, #reject_reports, #public_comment, #obfuscate) or one domain per line.
          Rows without a severity suspend; domains already covered by a block are skipped. You can check the list before anything is blocked.
        </span>
      </div>
      {busy && <p className="muted" role="status">{list ? 'Importing…' : 'Reading…'}</p>}

      {list && (
        <section className="admin-import-preview" aria-labelledby="block-import-title">
          <h3 id="block-import-title">{list.fileName}</h3>
          {blocks.length === 0 ? <p className="admin-empty">No new blocks in this file.</p> : (
            <>
              <p className="muted">Nothing is blocked yet. Servers that people here follow, or are followed from, are listed first and not ticked.</p>
              <div className="admin-table-wrap">
                <table className="admin-table">
                  <thead>
                    <tr>
                      <th>
                        <input type="checkbox" aria-label="Choose every domain" checked={all} onChange={() => setChosen(all ? new Set() : new Set(blocks.map(b => b.domain)))} />
                      </th>
                      <th>Domain</th>
                      <th>Severity</th>
                      <th>Also</th>
                      <th>Public comment</th>
                      <th>Follows</th>
                    </tr>
                  </thead>
                  <tbody>
                    {blocks.slice(0, shown).map(b => (
                      <tr key={b.domain}>
                        <td><input id={`import-${b.domain}`} type="checkbox" checked={chosen.has(b.domain)} onChange={() => toggle(b.domain)} /></td>
                        <td className="admin-wrap"><label htmlFor={`import-${b.domain}`}>{b.domain}</label></td>
                        <td>{SEVERITY_LABELS[b.severity] ?? b.severity}</td>
                        <td>{[b.rejectMedia && 'Reject media', b.rejectReports && 'Reject reports', b.obfuscate && 'Obfuscated'].filter(Boolean).join(', ')}</td>
                        <td className="admin-wrap">{b.publicComment}</td>
                        <td>
                          {b.followers + b.following > 0 && (
                            <span className={b.severity === 'suspend' ? 'admin-import-preview__warning' : undefined}>
                              {b.severity === 'suspend' && 'Ends '}{count(b.following, 'follow')} from here, {b.followers.toLocaleString()} from there
                            </span>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              {blocks.length > shown && (
                <button className="btn btn--sm" type="button" onClick={() => setShown(n => n + SHOWN)}>
                  Show more ({(blocks.length - shown).toLocaleString()} left)
                </button>
              )}
            </>
          )}
          {list.existing.length > 0 && <p className="muted">{count(list.existing.length, 'domain')} already blocked.</p>}
          {list.invalid.length > 0 && <p className="muted">Couldn’t read: {listed(list.invalid)}.</p>}
          {summary.suspends > 0 && (
            <p>
              Suspending {count(summary.suspends, 'server')} removes everything kept from {summary.suspends === 1 ? 'it' : 'them'} and ends follows both ways. This can’t be undone.
            </p>
          )}
          <div className="admin-actions">
            {blocks.length > 0 && (
              <button className={`btn ${summary.suspends > 0 ? 'btn--danger' : 'btn--primary'}`} type="button" disabled={busy || summary.total === 0} onClick={apply}>
                Block {count(summary.total, 'domain')}
              </button>
            )}
            <button className="btn" type="button" disabled={busy} onClick={() => setList(null)}>{blocks.length > 0 ? 'Cancel' : 'Close'}</button>
          </div>
        </section>
      )}
    </div>
  );
}
