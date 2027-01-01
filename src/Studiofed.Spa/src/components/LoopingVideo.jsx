import { useEffect, useState } from 'react';
import { useNearViewport } from '../hooks/useNearViewport';
import { blurHashUrl } from '../utils/blurhash';

// A GIF another server sent as a silent MP4 (Mastodon does this), played like an animated image: muted, looping,
// without controls, moving only while `playing`. Nothing is fetched until it's near the screen; then only enough
// to show its first frame, with the blurhash behind it until that arrives.
export function LoopingVideo({ url, alt, title, playing = false, blurHash, lazy = false, onError }) {
  const [element, setElement] = useState(null);
  const near = useNearViewport(element, { enabled: lazy });
  const load = !lazy || near;

  useEffect(() => {
    if (!element || !load) return;
    if (playing) element.play().catch(() => {});
    else element.pause();
  }, [element, playing, load]);

  const poster = blurHashUrl(blurHash) || undefined;
  return (
    <video
      ref={setElement}
      src={load ? url : undefined}
      poster={poster}
      muted
      loop
      playsInline
      disablePictureInPicture
      preload={load ? 'metadata' : 'none'}
      aria-label={alt}
      title={title}
      onError={onError}
    />
  );
}
