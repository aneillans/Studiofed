import { useState } from 'react';
import { NavLink } from 'react-router-dom';
import { useAuth } from '../contexts/AuthContext';
import { useBranding } from '../contexts/BrandingContext';
import { BrandMark } from './BrandMark';
import { AnnouncementBanners } from './AnnouncementBanners';
import { Avatar } from './Avatar';
import { PolicyLinks } from './PolicyLinks';
import { SessionNotice } from './SessionNotice';
import { SiteCredits } from './SiteCredits';
import { TwoFactorSettings } from './TwoFactorSettings';

export function AppShell({ children }) {
  const { user, sessionPending } = useAuth();
  const { name } = useBranding();
  const [codesShown, setCodesShown] = useState(false);

  return (
    <div className="app">
      <aside className="rail" aria-label="Primary">
        <NavLink className="rail__brand" to="/" aria-label={`${name} — home`}>
          <BrandMark wordClassName="rail__brand-word" />
        </NavLink>

        <nav className="rail__nav" aria-label="Sections">
          <NavLink
            className={({ isActive }) => `rail__link${isActive ? ' is-active' : ''}`}
            to="/feed"
          >
            <svg width="22" height="22" aria-hidden="true"><use href="#i-home" /></svg>
            <span className="rail__link-label">Feed</span>
          </NavLink>
          <NavLink
            className={({ isActive }) => `rail__link${isActive ? ' is-active' : ''}`}
            to="/explore"
          >
            <svg width="22" height="22" aria-hidden="true"><use href="#i-compass" /></svg>
            <span className="rail__link-label">Explore</span>
          </NavLink>
          {user && (
            <NavLink
              className={({ isActive }) => `rail__link${isActive ? ' is-active' : ''}`}
              to="/upload"
            >
              <svg width="22" height="22" aria-hidden="true"><use href="#i-plus" /></svg>
              <span className="rail__link-label">Create</span>
            </NavLink>
          )}
          <NavLink
            className={({ isActive }) => `rail__link${isActive ? ' is-active' : ''}`}
            to="/profile"
          >
            <svg width="22" height="22" aria-hidden="true"><use href="#i-user" /></svg>
            <span className="rail__link-label">Profile</span>
          </NavLink>
          {user?.isStaff && (
            <NavLink
              className={({ isActive }) => `rail__link${isActive ? ' is-active' : ''}`}
              to="/admin"
            >
              <svg width="22" height="22" aria-hidden="true"><use href="#i-settings" /></svg>
              <span className="rail__link-label">Admin</span>
            </NavLink>
          )}
        </nav>

        <PolicyLinks className="rail__policies" />
        <SiteCredits className="rail__credits" />

         {user ? (
           <NavLink className="rail__foot" to="/profile">
             <Avatar username={user.username} src={user.iconUrl} size="sm" />
             <span>
               <span className="rail__foot-name">{user.username}</span>
               <span className="rail__foot-handle">@{user.username}</span>
             </span>
           </NavLink>
         ) : sessionPending ? (
           <NavLink className="rail__foot" to="/profile">
             <Avatar size="sm" />
             <span>
               <span className="rail__foot-name">Your account</span>
               <span className="rail__foot-handle">loading…</span>
             </span>
           </NavLink>
         ) : (
           <NavLink className="rail__foot" to="/auth">
             <Avatar size="sm" />
             <span>
               <span className="rail__foot-name">Sign in</span>
               <span className="rail__foot-handle">or create account</span>
             </span>
           </NavLink>
         )}
      </aside>

      <div className="main">
        {user?.movedToUri && (
          <div className="moved-banner" role="status">
            This account has moved and is read-only. <NavLink to="/profile?tab=settings">Manage the move</NavLink>
          </div>
        )}
        <SessionNotice />
        <AnnouncementBanners />
        {/* An admin without two-factor sign-in can do nothing else until it's set up (the API refuses the rest). It stays
            open until they've saved their recovery codes, which are shown only once. */}
        {user && (user.twoFactorRequired || codesShown) ? (
          <div className="page" style={{ maxWidth: '560px', margin: '0 auto', padding: '32px 16px' }}>
            <TwoFactorSettings onCodesShown={setCodesShown} />
          </div>
        ) : children}
      </div>

       {/* Mobile tab bar */}
       <nav className="tabbar" aria-label="Primary mobile">
         <NavLink
           className={({ isActive }) => `tabbar__link${isActive ? ' is-active' : ''}`}
           to="/feed"
         >
           <svg width="24" height="24" aria-hidden="true"><use href="#i-home" /></svg>
           <span className="sr-only">Feed</span>
         </NavLink>
         <NavLink
           className={({ isActive }) => `tabbar__link${isActive ? ' is-active' : ''}`}
           to="/explore"
         >
           <svg width="24" height="24" aria-hidden="true"><use href="#i-compass" /></svg>
           <span className="sr-only">Explore</span>
         </NavLink>
         {user && (
           <NavLink
             className={({ isActive }) => `tabbar__link${isActive ? ' is-active' : ''}`}
             to="/upload"
           >
             <svg width="24" height="24" aria-hidden="true"><use href="#i-plus" /></svg>
             <span className="sr-only">Create</span>
           </NavLink>
         )}
         <NavLink
           className={({ isActive }) => `tabbar__link${isActive ? ' is-active' : ''}`}
           to="/profile"
         >
           <svg width="24" height="24" aria-hidden="true"><use href="#i-user" /></svg>
           <span className="sr-only">Profile</span>
         </NavLink>
         {user?.isStaff && (
           <NavLink
             className={({ isActive }) => `tabbar__link${isActive ? ' is-active' : ''}`}
             to="/admin"
           >
             <svg width="24" height="24" aria-hidden="true"><use href="#i-settings" /></svg>
             <span className="sr-only">Admin</span>
           </NavLink>
         )}
       </nav>
    </div>
  );
}

