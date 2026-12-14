import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { AccountCard } from '../components/AccountCard';
import { useAuth } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { fetchContactAccount, fetchDomainBlocks, fetchPolicyPage, fetchRules } from '../api/policies';
import '../styles/policy-pages.css';
import '../styles/profile-page.css';

function formatDay(value) {
  return new Date(value).toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' });
}

// Links between the pages, as on Mastodon's about pages.
function PolicyNav({ current }) {
  const links = [
    ['/about', 'About'],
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

const SEVERITY_LABELS = { suspend: 'Suspended', silence: 'Limited' };

// Who runs the server and how to reach them, as on Mastodon's about page. Hidden until an admin sets either.
function AboutContact() {
  const { contactUsername, contactEmail } = useBranding();
  const [account, setAccount] = useState(null);

  useEffect(() => {
    if (!contactUsername) return undefined;
    let mounted = true;
    fetchContactAccount(contactUsername).then(found => { if (mounted) setAccount(found); });
    return () => { mounted = false; };
  }, [contactUsername]);

  // A card fetched for an earlier username isn't shown.
  const admin = account?.username.toLowerCase() === contactUsername?.toLowerCase() ? account : null;
  if (!admin && !contactEmail) return null;
  return (
    <section className="about-contact">
      {admin && (
        <div className="about-contact__item">
          <h2>Administered by</h2>
          <AccountCard account={admin} compact />
        </div>
      )}
      {contactEmail && (
        <div className="about-contact__item">
          <h2>Contact</h2>
          <a className="about-contact__email" href={`mailto:${contactEmail}`}>{contactEmail}</a>
        </div>
      )}
    </section>
  );
}

// What the server is (the admin's about text) and, if the admin shows them, the servers it blocks.
export function AboutPage() {
  const [page, setPage] = useState(null);
  const [blocks, setBlocks] = useState(null);
  const [error, setError] = useState('');
  const { token } = useAuth();
  const { name: siteName } = useBranding();

  useEffect(() => { document.title = `About · ${siteName}`; }, [siteName]);

  useEffect(() => {
    fetchPolicyPage('about').then(setPage).catch(err => setError(err.message));
  }, []);

  useEffect(() => {
    fetchDomainBlocks(token).then(setBlocks);
  }, [token]);

  const withComments = blocks?.some(b => b.comment);

  return (
    <PolicyLayout title={`About ${siteName}`} current="/about">
      <AboutContact />
      {error && <div className="auth-error">{error}</div>}
      {page === null && !error && <p className="muted">Loading…</p>}
      {page && !page.html && <p className="muted">This server hasn&apos;t written about itself yet.</p>}
      {page?.html && <article className="policy-page__body" dangerouslySetInnerHTML={{ __html: page.html }} />}
      {blocks && (
        <section className="about-blocks">
          <h2>Moderated servers</h2>
          <p className="muted">
            You can usually see and interact with people on any server in the fediverse. These are the exceptions made here.
            Limited servers are kept out of public timelines, though you can still follow people there; nothing is seen
            from suspended servers, and nobody here can interact with them.
          </p>
          {blocks.length === 0 ? <p className="muted">No servers are blocked.</p> : (
            <div className="about-blocks__wrap">
              <table className="about-blocks__table">
                <thead>
                  <tr>
                    <th>Server</th>
                    <th>Severity</th>
                    {withComments && <th>Reason</th>}
                  </tr>
                </thead>
                <tbody>
                  {blocks.map(b => (
                    <tr key={`${b.domain}-${b.severity}`}>
                      <td>{b.domain}</td>
                      <td>{SEVERITY_LABELS[b.severity] ?? b.severity}</td>
                      {withComments && <td>{b.comment}</td>}
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}
    </PolicyLayout>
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
