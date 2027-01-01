import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { isRestrictedVisibility, useAuth } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { request } from '../api/request';
import { MediaImage } from '../components/MediaImage';
import { SensitiveCover } from '../components/SensitiveCover';
import { AnimatedBadge } from '../components/AnimatedBadge';
import { SiteCredits } from '../components/SiteCredits';
import { postPath } from '../api/posts';
import { usePlayback } from '../hooks/usePlayback';
import { useSensitive } from '../hooks/useSensitive';
import { imageAlt, postLabel } from '../utils/postText';
import { useDocumentTitle } from '../hooks/useDocumentTitle';
import '../styles/home-page.css';

// Enough to fill both rows on a wide screen; the strip hides what doesn't fit.
const RECENT_COUNT = 24;
// The image wall (landing 'wall') shows every row.
const WALL_COUNT = 60;

// The newest public posts as a two-row strip, each at its own proportions.
function RecentTile({ post }) {
  const sensitivity = useSensitive(post);
  const { playing, hover } = usePlayback(post.animated, { hold: sensitivity.hideMedia });
  const ratio = post.width > 0 && post.height > 0 ? post.width / post.height : 1.5;
  return (
    <Link
      to={postPath(post)}
      className="recent-tile"
      style={{ flex: `${ratio} 1 calc(var(--recent-row) * ${ratio.toFixed(3)})` }}
      aria-label={postLabel(post, sensitivity)}
      {...hover}
    >
      <SensitiveCover post={post} state={sensitivity} interactive={false}>
        <MediaImage
          url={post.mediaUrl}
          blurHash={post.blurHash}
          alt={imageAlt(post, sensitivity)}
          restricted={isRestrictedVisibility(post.visibility)}
          loading="lazy"
          sizes="(max-width: 860px) 50vw, 25vw"
          width={480}
          playing={playing}
        />
      </SensitiveCover>
      {post.animated && <AnimatedBadge />}
      <span className="recent-tile__by">@{post.username}</span>
    </Link>
  );
}

function RecentWork({ wall = false }) {
  const [posts, setPosts] = useState(null);

  useEffect(() => {
    let mounted = true;
    request(`/images?limit=${wall ? WALL_COUNT : RECENT_COUNT}`)
      .then(data => { if (mounted) setPosts(Array.isArray(data) ? data : data.items || []); })
      .catch(() => { if (mounted) setPosts([]); });
    return () => { mounted = false; };
  }, [wall]);

  if (posts === null) return null;

  return (
    <section className="index-section" aria-labelledby="recent-heading">
      <div className={`index-section__head${wall ? ' sr-only' : ''}`}>
        <h2 id="recent-heading">Recently shared</h2>
        {posts.length > 0 && !wall && (
          <Link className="index-section__more" to="/explore">
            Explore all <svg aria-hidden="true"><use href="#i-chevron" /></svg>
          </Link>
        )}
      </div>
      {posts.length === 0 ? (
        <div className="recent-empty">
          Nothing shared here yet. <Link to="/upload">Publish the first photo</Link>.
        </div>
      ) : (
        <div className={`recent-strip${wall ? ' recent-strip--wall' : ''}`}>
          {posts.map(post => <RecentTile key={post.id} post={post} />)}
        </div>
      )}
    </section>
  );
}

// The site's footer: shown on every kind of home page, as it carries the policy links.
function IndexFoot() {
  const { token } = useAuth();
  const { name } = useBranding();
  return (
    <footer className="index-foot">
      <span className="index-foot__word">{name}<span>{window.location.host}</span></span>
      <nav className="index-foot__links" aria-label="Footer">
        <Link to="/explore">Explore</Link>
        {token ? <Link to="/feed">Your feed</Link> : <Link to="/auth">Sign in</Link>}
        <Link to="/rules">Rules</Link>
        <Link to="/privacy-policy">Privacy</Link>
        <Link to="/terms-of-service">Terms</Link>
      </nav>
      <small>Made for the image.</small>
      <SiteCredits className="index-foot__credits" />
    </footer>
  );
}

export function HomePage() {
  const { token } = useAuth();
  const { name, landing, introHeadline, introText, loaded } = useBranding();
  useDocumentTitle('');

  // Until the branding loads, so the built-in intro doesn't flash up on a server that replaced it.
  if (!loaded) return <main />;

  if (landing === 'wall') {
    return (
      <main>
        <div className="index-wrap index-wrap--wall">
          <h1 className="sr-only">{name}</h1>
          <RecentWork wall />
          <IndexFoot />
        </div>
      </main>
    );
  }

  const custom = landing === 'custom';
  return (
    <main>
      {/* Hero */}

      <div className="index-wrap">
        <header className="index-hero">
          <div>
            <div className="index-hero__eyebrow">{name} — for photographers, artists &amp; art collectors</div>
            {custom ? (
              <>
                {introHeadline && <h1>{introHeadline}</h1>}
                {introText && <p className="index-hero__text">{introText}</p>}
              </>
            ) : (
              <>
                <h1>A quieter home for your&nbsp;best <em>photographs</em> and <em>images</em>.</h1>
                <p>
                  {name} is a gallery-first community for photographers and visual artists — no algorithmic
                  noise, no vanity metrics shouting over the work. Just the image, the way it was made,
                  and the people who care.
                </p>
              </>
            )}
            <div className="index-hero__cta">
              <Link className="btn btn--primary" to="/feed">Open the feed</Link>
              <Link className="btn" to="/explore">Explore images</Link>
            </div>
          </div>
          {/*<div className="index-collage" aria-hidden="true">*/}
          {/*  <div className="photo photo--dusk c1" />*/}
          {/*  <div className="photo photo--mono c2" />*/}
          {/*  <div className="photo photo--forest c3" />*/}
          {/*  <div className="photo photo--ocean c4" />*/}
          {/*</div>*/}
        </header>

        <RecentWork />

        <section className="index-points" aria-label={`What ${name} does differently`}>
          <div className="index-point">
            <svg aria-hidden="true"><use href="#i-star" /></svg>
            <h3>Your licence on every frame</h3>
            <p>Pick All Rights Reserved, CC0 or a Creative Commons licence for each post. It&rsquo;s written along the bottom of the image, with your handle if you like, and your originals stay clean.</p>
          </div>
          <div className="index-point">
            <svg aria-hidden="true"><use href="#i-globe" /></svg>
            <h3>Followed from anywhere</h3>
            <p>{name} speaks ActivityPub. People on Mastodon, Pixelfed and the rest of the fediverse follow you at <code>@you@{window.location.host}</code>, and like and reply from where they are.</p>
          </div>
          <div className="index-point">
            <svg aria-hidden="true"><use href="#i-lock" /></svg>
            <h3>You choose who sees it</h3>
            <p>Public, unlisted, followers only or just you, per post. Approve followers by hand, and put a content warning on anything that needs one.</p>
          </div>
        </section>

        <section className="index-cta">
          {token ? (
            <>
              <div>
                <h2>Got a new frame?</h2>
                <p>Share it with the people who follow your work.</p>
              </div>
              <div className="index-cta__actions">
                <Link className="btn btn--primary" to="/upload">Publish work</Link>
                <Link className="btn" to="/profile">Your gallery</Link>
              </div>
            </>
          ) : (
            <>
              <div>
                <h2>Show your work here.</h2>
                <p>An account takes a minute. Bring your followers from anywhere on the fediverse.</p>
              </div>
              <div className="index-cta__actions">
                <Link className="btn btn--primary" to="/auth?mode=register">Create an account</Link>
                <Link className="btn" to="/auth">Sign in</Link>
              </div>
            </>
          )}
        </section>

        <IndexFoot />
      </div>
    </main>
  );
}

