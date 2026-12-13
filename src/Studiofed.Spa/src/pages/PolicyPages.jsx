import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { useBranding } from '../contexts/BrandingContext';
import { fetchPolicyPage, fetchRules } from '../api/policies';
import '../styles/policy-pages.css';

function formatDay(value) {
  return new Date(value).toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' });
}

// Links between the three pages, as on Mastodon's about pages.
function PolicyNav({ current }) {
  const links = [
    ['/rules', 'Server rules'],
    ['/privacy-policy', 'Privacy policy'],
    ['/terms-of-service', 'Terms of service'],
  ];
  return (
    <nav className="policy-nav" aria-label="Server policies">
      {links.map(([to, label]) => (
        <Link key={to} to={to} className={`chip${current === to ? ' is-on' : ''}`} aria-current={current === to ? 'page' : undefined}>{label}</Link>
      ))}
    </nav>
  );
}

function PolicyLayout({ title, current, children }) {
  return (
    <main>
      <div className="topbar">
        <span className="topbar__title">{title}</span>
      </div>
      <div className="policy-page">
        <PolicyNav current={current} />
        <h1 className="policy-page__title">{title}</h1>
        {children}
      </div>
    </main>
  );
}

export function RulesPage() {
  const [rules, setRules] = useState(null);
  const [error, setError] = useState('');
  const { name: siteName } = useBranding();

  useEffect(() => { document.title = `Server rules · ${siteName}`; }, [siteName]);

  useEffect(() => {
    fetchRules().then(setRules).catch(err => setError(err.message));
  }, []);

  return (
    <PolicyLayout title="Server rules" current="/rules">
      {error && <div className="auth-error">{error}</div>}
      {rules === null && !error && <p className="muted">Loading…</p>}
      {rules?.length === 0 && <p className="muted">This server hasn&apos;t published any rules.</p>}
      {rules?.length > 0 && (
        <ol className="rules-list">
          {rules.map(rule => (
            <li key={rule.id}>
              <span className="rules-list__text">{rule.text}</span>
              {rule.hint && <span className="rules-list__hint">{rule.hint}</span>}
            </li>
          ))}
        </ol>
      )}
    </PolicyLayout>
  );
}

// The privacy policy or terms of service. The HTML is rendered by the API from the admin's Markdown, with raw HTML
// escaped and unsafe links removed.
export function PolicyPage({ slug }) {
  const [page, setPage] = useState(null);
  const [error, setError] = useState('');
  const { name: siteName } = useBranding();

  useEffect(() => {
    setPage(null);
    fetchPolicyPage(slug)
      .then(setPage)
      .catch(err => setError(err.message));
  }, [slug]);

  useEffect(() => {
    if (page) document.title = `${page.title} · ${siteName}`;
  }, [page, siteName]);

  const title = page?.title ?? (slug === 'terms-of-service' ? 'Terms of Service' : 'Privacy Policy');
  const upcoming = page?.effectiveDate && new Date(page.effectiveDate) > new Date();

  return (
    <PolicyLayout title={title} current={`/${slug}`}>
      {error && <div className="auth-error">{error}</div>}
      {page === null && !error && <p className="muted">Loading…</p>}
      {page && !page.html && <p className="muted">This server hasn&apos;t published its {title.toLowerCase()}.</p>}
      {page?.html && (
        <>
          <p className="policy-page__meta muted">
            {page.updatedUtc ? `Last updated ${formatDay(page.updatedUtc)}` : 'The standard Studiofed policy; this server hasn’t written its own.'}
            {page.effectiveDate && ` · ${upcoming ? 'Takes effect' : 'In effect since'} ${formatDay(page.effectiveDate)}`}
          </p>
          {page.changelog && (
            <aside className="policy-page__changes">
              <h2>What&apos;s changed</h2>
              <p>{page.changelog}</p>
            </aside>
          )}
          <article className="policy-page__body" dangerouslySetInnerHTML={{ __html: page.html }} />
        </>
      )}
    </PolicyLayout>
  );
}
