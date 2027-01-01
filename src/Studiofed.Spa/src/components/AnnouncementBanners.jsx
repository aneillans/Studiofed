import { useEffect, useState } from 'react';
import { useAuth } from '../contexts/AuthContext';
import { dismissAnnouncement, fetchAnnouncements } from '../api/announcements';
import { getStored, setStored } from '../storage';

// Signed-out visitors' dismissals stay in this browser; signed-in users' are kept by the server.
const DISMISSED_KEY = 'studiofed_dismissed_announcements';

function locallyDismissed() {
  try {
    return JSON.parse(getStored(DISMISSED_KEY)) || [];
  } catch {
    return [];
  }
}

// The site-wide announcements, each shown until the person marks it read.
export function AnnouncementBanners() {
  const { token, user } = useAuth();
  const [announcements, setAnnouncements] = useState([]);
  // Wait for a saved session to load, so the list isn't fetched signed out first.
  const ready = !token || user;
  const viewer = user?.id ?? null;

  useEffect(() => {
    if (!ready) return undefined;
    let live = true;
    fetchAnnouncements(viewer ? token : null)
      .then(list => {
        const hidden = viewer ? [] : locallyDismissed();
        if (live) setAnnouncements(list.filter(a => !hidden.includes(a.id)));
      })
      .catch(() => { if (live) setAnnouncements([]); });
    return () => { live = false; };
    // token changes only with the viewer
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ready, viewer]);

  async function dismiss(id) {
    setAnnouncements(list => list.filter(a => a.id !== id));
    if (viewer) {
      await dismissAnnouncement(id, token).catch(() => {});
    } else {
      // Keep only ids still showing, so the list doesn't grow forever.
      const showing = announcements.map(a => a.id);
      setStored(DISMISSED_KEY, JSON.stringify([...locallyDismissed().filter(x => showing.includes(x)), id]));
    }
  }

  if (announcements.length === 0) return null;
  return (
    <div className="announcements" role="region" aria-label="Announcements">
      {announcements.map(a => (
        <div key={a.id} className="announcement">
          <div className="announcement__body" dangerouslySetInnerHTML={{ __html: a.html }} />
          <button className="btn btn--sm" type="button" onClick={() => dismiss(a.id)}>Mark as read</button>
        </div>
      ))}
    </div>
  );
}
