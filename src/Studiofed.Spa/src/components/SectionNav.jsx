import { useEffect, useRef } from 'react';
import { Link, useSearchParams } from 'react-router-dom';

// Links to the sections of a page (see useSection), the open one marked as current. sections are { id, label, badge? };
// with chips they look like filter chips, not tabs.
export function SectionNav({ label, sections, current, chips = false }) {
  const [params] = useSearchParams();
  const nav = useRef(null);

  // On a narrow screen the row scrolls sideways.
  useEffect(() => {
    const row = nav.current;
    const link = row.querySelector('[aria-current]');
    if (link) row.scrollLeft = link.offsetLeft - row.offsetLeft - (row.clientWidth - link.offsetWidth) / 2;
  }, [current]);

  function address(id, index) {
    const next = new URLSearchParams(params);
    if (index === 0) next.delete('tab');
    else next.set('tab', id);
    return { search: next.toString() };
  }

  return (
    <nav ref={nav} className={chips ? 'admin-tabs' : 'profile-tabs'} aria-label={label}>
      {sections.map(({ id, label: text, badge }, index) => (
        <Link
          key={id}
          className={chips ? `chip${id === current ? ' is-on' : ''}` : undefined}
          aria-current={id === current ? 'page' : undefined}
          to={address(id, index)}
        >
          {text}
          {badge && <> <span className="profile-tabs__badge">{badge}</span></>}
        </Link>
      ))}
    </nav>
  );
}
