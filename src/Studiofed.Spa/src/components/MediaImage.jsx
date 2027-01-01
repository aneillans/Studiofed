import { useEffect, useRef, useState } from 'react';
import { ANIMATED_WIDTHS, MEDIA_WIDTHS, animatedSrcSet, animatedUrlAt, mediaSrcSet, mediaUrlAt, useAuth } from '../contexts/AuthContext';
import { isExternalUrl } from '../api/posts';
import { blurHashUrl } from '../utils/blurhash';
import { useNearViewport } from '../hooks/useNearViewport';
import { LoopingVideo } from './LoopingVideo';

// Stands in for an image until it's fetched, so the element has a box to measure and watch.
const BLANK = 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7';

// The smallest rendition that fills `shown` CSS pixels on this screen, and never more than `max`.
function fittingWidth(shown, max) {
  const needed = shown * (window.devicePixelRatio || 1);
  const fits = MEDIA_WIDTHS.find(w => w >= needed) ?? MEDIA_WIDTHS[MEDIA_WIDTHS.length - 1];
  return Math.min(fits, max);
}

const FAILED = {
  missing: 'This image isn’t available any more.',
  signedOut: 'Your session has ended. Sign in to see this image.',
  failed: 'This image couldn’t be loaded.',
};

function reasonFor(status) {
  if (status === 401) return 'signedOut';
  return status === 404 || status === 410 ? 'missing' : 'failed';
}

// Stands in for an image that couldn't be loaded, for a reason in FAILED. Small ones (in a grid, or a link) show an icon, with the words for
// screen readers; `detailed` ones say it. An empty alt means the image is decorative or covered, so nothing is said of it.
function MediaFailed({ alt, reason, onRetry, detailed }) {
  const text = FAILED[reason];
  const icon = <svg aria-hidden="true"><use href="#i-image" /></svg>;
  if (!detailed) {
    return alt
      ? <span className="media-failed" role="img" aria-label={`${alt} (${text})`} title={text}>{icon}</span>
      : <span className="media-failed" aria-hidden="true">{icon}</span>;
  }
  return (
    <span className="media-failed">
      {icon}
      <span>{text}</span>
      {alt && <span className="media-failed__alt">{alt}</span>}
      {onRetry && <button className="btn btn--sm" type="button" onClick={onRetry}>Try again</button>}
    </span>
  );
}

// Public and unlisted media loads directly, letting the browser pick a rendition from srcset using `sizes`.
// Restricted media (followers-only / private) needs the owner's bearer token, which an <img> tag cannot send,
// so one rendition is fetched and shown from a blob URL: the smallest that fills the image's box, at most `width`.
// With loading="lazy", nothing is fetched until the image is near the screen (see `near`).
// With a blurHash, its blurred picture shows behind the image until the image has loaded.
// An animated image shows its first frame (the ordinary renditions) until `playing`, then its moving copy, which
// only comes in two widths (ANIMATED_WIDTHS). With `video` (a GIF another server sent as an MP4) it's a LoopingVideo.
// An image that can't be loaded is replaced by a note saying so, with its alt text: see MediaFailed. Set `retry` where
// there's room for a button to try again, and not inside a link.
// `title` is the hover tooltip, usually the alt text; leave it out where the alt text should stay unseen.
export function MediaImage({ url, alt, title, restricted = false, token = '', loading, sizes = '100vw', width = 960, blurHash, playing = false, video = false, retry = false }) {
  const [blobUrl, setBlobUrl] = useState('');
  // The blob on screen stays until its replacement (the moving copy, say) has arrived, then is released.
  const shownBlob = useRef('');
  const [element, setElement] = useState(null);
  // Once the image is in, the placeholder goes, so it never shows through transparent parts.
  const [loadedUrl, setLoadedUrl] = useState('');
  const fetches = restricted && Boolean(url) && Boolean(token);
  // Lazy images wait until they're near the screen. The browser's own loading="lazy" can't tell where that is when
  // the page scrolls inside an element, as this app does, and fetches far ahead; this watches the real container.
  const lazy = loading === 'lazy';
  const near = useNearViewport(element, { enabled: lazy && Boolean(url) });
  const ready = fetches && (!lazy || near);
  const [fetchWidth, setFetchWidth] = useState(null);
  const reportRefused = useAuth()?.reportRefused;
  // The last failure: { url, token, reason }.
  const [failure, setFailure] = useState(null);
  const [attempt, setAttempt] = useState(0);

  // Measured once, when it's time to fetch: the box the placeholder takes is the box the image will fill.
  useEffect(() => {
    if (ready && element && fetchWidth === null) setFetchWidth(fittingWidth(element.clientWidth || width, width));
  }, [ready, element, fetchWidth, width]);

  useEffect(() => {
    if (!ready || fetchWidth === null) return undefined;

    let cancelled = false;

    const source = playing ? animatedUrlAt(url, fetchWidth) : mediaUrlAt(url, fetchWidth);
    fetch(source, { headers: { Authorization: `Bearer ${token}` } })
      .then(res => {
        if (res.ok) return res.blob();
        throw Object.assign(new Error(`Request failed (${res.status})`), { status: res.status });
      })
      .then(blob => {
        if (cancelled) return;
        const previous = shownBlob.current;
        shownBlob.current = URL.createObjectURL(blob);
        setBlobUrl(shownBlob.current);
        if (previous) URL.revokeObjectURL(previous);
      })
      .catch(err => {
        if (cancelled) return;
        if (err.status === 401) reportRefused?.(token);
        // With a picture on screen already, that stays.
        if (!shownBlob.current) setFailure({ url, token, reason: reasonFor(err.status) });
      });

    return () => { cancelled = true; };
  }, [ready, url, token, fetchWidth, playing, attempt, reportRefused]);

  useEffect(() => () => {
    if (shownBlob.current) URL.revokeObjectURL(shownBlob.current);
  }, []);

  if (!url) return null;
  // Signing in again is a new chance; being signed out isn't.
  if (failure?.url === url && (!token || failure.token === token)) {
    const tryAgain = () => {
      setFailure(null);
      setAttempt(n => n + 1);
    };
    return <MediaFailed alt={alt} reason={failure.reason} onRetry={retry && failure.reason === 'failed' ? tryAgain : null} detailed={retry} />;
  }
  // The browser doesn't say why an image it loads itself failed.
  const onError = () => setFailure({ url, token, reason: 'failed' });
  if (video) return <LoopingVideo url={url} alt={alt} title={title} playing={playing} blurHash={blurHash} lazy={lazy} onError={onError} />;
  const placeholder = loadedUrl === url ? null : blurHashUrl(blurHash);
  const style = placeholder ? { backgroundImage: `url(${placeholder})`, backgroundSize: '100% 100%' } : undefined;
  const onLoad = () => setLoadedUrl(url);
  if (!restricted && lazy && !near) return <img ref={setElement} src={placeholder || BLANK} alt="" aria-hidden="true" />;
  if (!restricted) {
    // Remote images: no srcset (there's one size), and no referrer sent to the other server.
    if (isExternalUrl(url)) return <img src={url} alt={alt} title={title} loading={loading} decoding="async" referrerPolicy="no-referrer" style={style} onLoad={onLoad} onError={onError} />;
    // In this order: the placeholder's element gets these one at a time, and Safari fetches what it has after each.
    if (playing) {
      const moving = Math.min(width, ANIMATED_WIDTHS[ANIMATED_WIDTHS.length - 1]);
      return <img sizes={sizes} srcSet={animatedSrcSet(url)} src={animatedUrlAt(url, moving)} alt={alt} title={title} decoding="async" style={style} onLoad={onLoad} onError={onError} />;
    }
    return <img loading={loading} sizes={sizes} srcSet={mediaSrcSet(url)} src={mediaUrlAt(url, width)} alt={alt} title={title} decoding="async" style={style} onLoad={onLoad} onError={onError} />;
  }
  if (blobUrl) return <img src={blobUrl} alt={alt} title={title} decoding="async" style={style} onLoad={onLoad} onError={onError} />;
  return <img ref={setElement} src={placeholder || BLANK} alt="" aria-hidden="true" />;
}
