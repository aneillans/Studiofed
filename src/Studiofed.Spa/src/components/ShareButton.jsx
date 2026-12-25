import { useState } from 'react';

// Shares a post's address: the system share sheet where there is one (phones), otherwise copies it.
// Remote posts share their original on the author's server. A content warning goes with the link in place of the caption.
export function ShareButton({ post, className = 'icon-btn', size }) {
  const [copied, setCopied] = useState(false);
  const url = post.remote && post.url ? post.url : `${window.location.origin}/photo/${post.id}`;

  async function share() {
    if (navigator.share) {
      try {
        await navigator.share({ url, title: post.contentWarning || post.caption || undefined });
        return;
      } catch (err) {
        if (err?.name === 'AbortError') return;
      }
    }
    if (await copyText(url)) {
      setCopied(true);
      setTimeout(() => setCopied(false), 2000);
    }
  }

  return (
    <button className={`${className}${copied ? ' is-on' : ''}`} type="button" aria-label={copied ? 'Link copied' : 'Share'} title={copied ? 'Link copied' : 'Copy link'} onClick={share}>
      <svg width={size} height={size} aria-hidden="true"><use href={copied ? '#i-check' : '#i-send'} /></svg>
    </button>
  );
}

// The clipboard API, then the older select-and-copy for pages it refuses (plain http on another host, say).
async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    const area = document.createElement('textarea');
    area.value = text;
    area.setAttribute('readonly', '');
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    area.select();
    try {
      return document.execCommand('copy');
    } catch {
      return false;
    } finally {
      area.remove();
    }
  }
}
