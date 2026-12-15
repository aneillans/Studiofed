import { useEffect, useRef, useState } from 'react';
import { ANIMATED_WIDTHS, MEDIA_WIDTHS, animatedSrcSet, animatedUrlAt, mediaSrcSet, mediaUrlAt } from '../contexts/AuthContext';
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

// Public and unlisted media loads directly, letting the browser pick a rendition from srcset using `sizes`.
// Restricted media (followers-only / private) needs the owner's bearer token, which an <img> tag cannot send,
// so one rendition is fetched and shown from a blob URL: the smallest that fills the image's box, at most `width`.
// With loading="lazy", nothing is fetched until the image is near the screen (see `near`).
// With a blurHash, its blurred picture shows behind the image until the image has loaded.
// An animated image shows its first frame (the ordinary renditions) until `playing`, then its moving copy, which
// only comes in two widths (ANIMATED_WIDTHS). With `video` (a GIF another server sent as an MP4) it's a LoopingVideo.
// `title` is the hover tooltip, usually the alt text; leave it out where the alt text should stay unseen.
export function MediaImage({ url, alt, title, restricted = false, token = '', loading, sizes = '100vw', width = 960, blurHash, playing = false, video = false }) {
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

  // Measured once, when it's time to fetch: the box the placeholder takes is the box the image will fill.
  useEffect(() => {
    if (ready && element && fetchWidth === null) setFetchWidth(fittingWidth(element.clientWidth || width, width));
  }, [ready, element, fetchWidth, width]);

  useEffect(() => {
    if (!ready || fetchWidth === null) return undefined;

    let cancelled = false;

    const source = playing ? animatedUrlAt(url, fetchWidth) : mediaUrlAt(url, fetchWidth);
    fetch(source, { headers: { Authorization: `Bearer ${token}` } })
      .then(res => (res.ok ? res.blob() : null))
      .then(blob => {
        if (!blob || cancelled) return;
        const previous = shownBlob.current;
        shownBlob.current = URL.createObjectURL(blob);
        setBlobUrl(shownBlob.current);
        if (previous) URL.revokeObjectURL(previous);
      })
      .catch(() => {});

    return () => { cancelled = true; };
  }, [ready, url, token, fetchWidth, playing]);

  useEffect(() => () => {
    if (shownBlob.current) URL.revokeObjectURL(shownBlob.current);
  }, []);

  if (!url) return null;
  if (video) return <LoopingVideo url={url} alt={alt} title={title} playing={playing} blurHash={blurHash} lazy={lazy} />;
  const placeholder = loadedUrl === url ? null : blurHashUrl(blurHash);
  const style = placeholder ? { backgroundImage: `url(${placeholder})`, backgroundSize: '100% 100%' } : undefined;
  const onLoad = () => setLoadedUrl(url);
  if (!restricted && lazy && !near) return <img ref={setElement} src={placeholder || BLANK} alt="" aria-hidden="true" />;
  if (!restricted) {
    // Remote images: no srcset (there's one size), and no referrer sent to the other server.
    if (isExternalUrl(url)) return <img src={url} alt={alt} title={title} loading={loading} decoding="async" referrerPolicy="no-referrer" style={style} onLoad={onLoad} />;
    if (playing) {
      const moving = Math.min(width, ANIMATED_WIDTHS[ANIMATED_WIDTHS.length - 1]);
      return <img src={animatedUrlAt(url, moving)} srcSet={animatedSrcSet(url)} sizes={sizes} alt={alt} title={title} decoding="async" style={style} onLoad={onLoad} />;
    }
    return <img src={mediaUrlAt(url, width)} srcSet={mediaSrcSet(url)} sizes={sizes} alt={alt} title={title} loading={loading} decoding="async" style={style} onLoad={onLoad} />;
  }
  if (blobUrl) return <img src={blobUrl} alt={alt} title={title} decoding="async" style={style} onLoad={onLoad} />;
  return <img ref={setElement} src={placeholder || BLANK} alt="" aria-hidden="true" />;
}
