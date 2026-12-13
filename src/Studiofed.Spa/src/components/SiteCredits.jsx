import { useEffect, useState } from 'react';
import { fetchServerVersion, webVersion } from '../api/instance';
import '../styles/policy-pages.css';

const SOURCE_URL = 'https://github.com/aneillans/Studiofed';

// Copyright and the running version, under the policy links and in the home page footer. The server's version
// leads; the web app's is added only when the two were deployed from different builds.
export function SiteCredits({ className = '' }) {
  const [server, setServer] = useState(null);

  useEffect(() => {
    let live = true;
    fetchServerVersion().then(info => live && setServer(info));
    return () => { live = false; };
  }, []);

  const web = webVersion();
  const version = server?.version ?? web;
  const title = server && server.version !== web ? `Server ${server.version}, web app ${web}` : undefined;

  return (
    <p className={`site-credits ${className}`.trim()}>
      <span>© {new Date().getFullYear()} {window.location.host}</span>
      <a href={server?.source ?? SOURCE_URL} target="_blank" rel="noreferrer" title={title}>
        Studiofed v{version}{title ? ` (web v${web})` : ''}
      </a>
    </p>
  );
}
