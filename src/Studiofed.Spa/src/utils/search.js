// The search boxes filter what's on screen as you type. Enter on "#tag" opens that tag; on "@name" or
// "@name@server" opens that profile.
export function searchTarget(query) {
  const q = query.trim();
  const tag = /^#([\p{L}\p{N}_]+)$/u.exec(q);
  if (tag) return `/explore?tag=${encodeURIComponent(tag[1].toLowerCase())}`;
  const person = /^@([A-Za-z0-9_.-]+(?:@[A-Za-z0-9.-]+\.[A-Za-z]{2,})?)$/.exec(q);
  if (person) return `/@${person[1]}`;
  return null;
}

// True when a post matches the box: caption, author or one of its tags. A leading # or @ is ignored here. A caption
// behind a content warning only counts for viewers who have those open (expandWarnings); for others the warning does.
export function matchesSearch(post, query, { expandWarnings = false } = {}) {
  const q = query.trim().replace(/^[#@]/, '').toLowerCase();
  if (!q) return true;
  const caption = post.contentWarning && !expandWarnings ? '' : post.caption;
  return (caption || '').toLowerCase().includes(q)
    || (post.contentWarning || '').toLowerCase().includes(q)
    || (post.username || '').toLowerCase().includes(q)
    || (post.displayName || '').toLowerCase().includes(q)
    || (post.tags || []).some(t => t.toLowerCase().includes(q));
}
