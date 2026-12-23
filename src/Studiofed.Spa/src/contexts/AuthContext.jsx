import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';

function getRuntimeApiBase() {
  if (typeof window === 'undefined') return undefined;
  const runtime = window.__STUDIOFED_CONFIG__?.API_BASE_URL;
  return typeof runtime === 'string' && runtime.trim() ? runtime.trim() : undefined;
}

const apiBase = getRuntimeApiBase() ?? import.meta.env.VITE_API_BASE_URL ?? 'http://localhost:8080';

export function getAuthBase() {
  const trimmed = (apiBase || '').replace(/\/+$/, '');
  return trimmed.endsWith('/api') ? trimmed : `${trimmed}/api`;
}

// The API returns media as app-relative paths (for example /api/media/{id}). When the API lives on a
// different origin (local Vite dev), resolve them against that origin.
export function resolveMediaUrl(url) {
  if (!url || !url.startsWith('/') || !/^https?:\/\//i.test(apiBase || '')) return url;
  return `${new URL(apiBase).origin}${url}`;
}

// Widths the API renders as WebP (MediaRenditionService.Widths); any other request snaps up to one of these.
export const MEDIA_WIDTHS = [480, 960, 1600, 2400];

function isPostMedia(url) {
  return typeof url === 'string' && url.startsWith('/api/media/');
}

// A post image at (at most) the given width. Other URLs, such as remote media, are returned as they are.
// Watermarked images already carry ?v= (the watermark's version), so the width joins it.
export function mediaUrlAt(url, width) {
  if (!isPostMedia(url)) return resolveMediaUrl(url);
  return `${resolveMediaUrl(url)}${url.includes('?') ? '&' : '?'}w=${width}`;
}

export function mediaSrcSet(url) {
  if (!isPostMedia(url)) return undefined;
  return MEDIA_WIDTHS.map(width => `${mediaUrlAt(url, width)} ${width}w`).join(', ');
}

// Widths the API renders an animation's moving copy at (MediaRenditionService.AnimatedWidths).
export const ANIMATED_WIDTHS = [480, 960];

// The moving copy of an animated post image, at (at most) the given width.
export function animatedUrlAt(url, width) {
  if (!isPostMedia(url)) return resolveMediaUrl(url);
  const snapped = ANIMATED_WIDTHS.find(w => w >= width) ?? ANIMATED_WIDTHS[ANIMATED_WIDTHS.length - 1];
  return `${mediaUrlAt(url, snapped)}&animated=true`;
}

export function animatedSrcSet(url) {
  if (!isPostMedia(url)) return undefined;
  return ANIMATED_WIDTHS.map(width => `${animatedUrlAt(url, width)} ${width}w`).join(', ');
}

export function getImagesEndpoint(limit = 30, tag = '') {
  const trimmed = (apiBase || '').replace(/\/+$/, '');
  const base = trimmed.endsWith('/api') ? trimmed : `${trimmed}/api`;
  const tagQuery = tag ? `&tag=${encodeURIComponent(tag)}` : '';
  return `${base}/images?limit=${limit}${tagQuery}`;
}

export function isRestrictedVisibility(visibility) {
  return visibility === 'FollowersOnly' || visibility === 'Private';
}

export function formatVisibility(visibility) {
  return visibility === 'FollowersOnly' ? 'Followers' : visibility || 'Public';
}

const AuthContext = createContext(null);

export function AuthProvider({ children }) {
  const [token, setToken] = useState(() => localStorage.getItem('studiofed_token') || '');
  const [user, setUser] = useState(null);
  const [authLoading, setAuthLoading] = useState(false);

  const authBase = useMemo(() => getAuthBase(), []);

  const fetchCurrentUser = useCallback(async (activeToken) => {
    const res = await fetch(`${authBase}/auth/me`, {
      headers: { Authorization: `Bearer ${activeToken}` },
    });
    if (!res.ok) throw new Error('Session expired');
    return res.json();
  }, [authBase]);

  useEffect(() => {
    let mounted = true;

    async function loadMe() {
      if (!token) {
        setUser(null);
        return;
      }
      setAuthLoading(true);
      try {
        const payload = await fetchCurrentUser(token);
        if (mounted) setUser(payload);
      } catch {
        if (mounted) {
          localStorage.removeItem('studiofed_token');
          setToken('');
          setUser(null);
        }
      } finally {
        if (mounted) setAuthLoading(false);
      }
    }

    loadMe();
    return () => { mounted = false; };
  }, [fetchCurrentUser, token]);

  function saveToken(t) {
    localStorage.setItem('studiofed_token', t);
    setToken(t);
  }

  function logout() {
    // End the session on the server too, so a copied token stops working. Signing out here doesn't wait for it.
    if (token) fetch(`${authBase}/auth/logout`, { method: 'POST', headers: { Authorization: `Bearer ${token}` } }).catch(() => {});
    localStorage.removeItem('studiofed_token');
    setToken('');
    setUser(null);
  }

  async function login(usernameOrEmail, password) {
    const res = await fetch(`${authBase}/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ usernameOrEmail, password }),
    });
    const payload = await res.json();
    if (!res.ok) {
      // code says why a sign-up can't sign in yet: email_unconfirmed, pending_approval or awaiting_info; or
      // two_factor_required, with the challenge, methods and passkeyOptions for the second step.
      const error = new Error(payload.error || 'Login failed');
      error.code = payload.code;
      if (payload.code === 'two_factor_required') {
        error.secondFactor = { challenge: payload.challenge, methods: payload.methods || [], passkeyOptions: payload.passkeyOptions || null };
      }
      throw error;
    }
    saveToken(payload.token);
    setUser(payload.user);
    return payload.user;
  }

  // Resolves to the API's status: 'signed-in' (and signs in), 'confirm-email' or 'pending-approval'.
  async function register({ username, email, password, inviteCode, reason, agreement }) {
    const res = await fetch(`${authBase}/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username, email, password, inviteCode: inviteCode || null, reason: reason || null, agreement: Boolean(agreement) }),
    });
    const payload = await res.json();
    if (!res.ok) throw new Error(payload.error || payload.title || 'Registration failed');
    if (payload.status === 'signed-in') startSession(payload.token, payload.user);
    return payload.status;
  }

  // Signs in with a session the API has just issued (after sign-up or email confirmation).
  function startSession(newToken, newUser) {
    saveToken(newToken);
    setUser(newUser);
  }

  async function forgotPassword(usernameOrEmail) {
    const res = await fetch(`${authBase}/auth/forgot-password`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ usernameOrEmail }),
    });
    const payload = await res.json();
    if (!res.ok) throw new Error(payload.error || 'Request failed');
    return payload;
  }

  async function resetPassword(resetToken, newPassword) {
    const res = await fetch(`${authBase}/auth/reset-password`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ token: resetToken, newPassword }),
    });
    const payload = await res.json();
    if (!res.ok) throw new Error(payload.error || 'Reset failed');
    return payload;
  }

  async function refreshUser() {
    if (!token) {
      setUser(null);
      return null;
    }

    const payload = await fetchCurrentUser(token);
    setUser(payload);
    return payload;
  }

  // Sends only the fields given: email, displayName, summary, manuallyApprovesFollowers.
  async function updateProfile(fields) {
    if (!token) throw new Error('Authentication required');

    const res = await fetch(`${authBase}/profile`, {
      method: 'PUT',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${token}`,
      },
      body: JSON.stringify(fields),
    });

    const payload = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(payload.error || payload.detail || 'Profile update failed');
    mergeUser(payload.user);
    return payload.user;
  }

  // The profile endpoints answer with the profile, which lacks parts of the signed-in user (movedToUri,
  // twoFactorRequired...), so it updates the user rather than replacing it.
  function mergeUser(profile) {
    setUser((current) => (current ? { ...current, ...profile } : profile));
  }

  async function updateProfileImage(file) {
    if (!token) throw new Error('Authentication required');

    const body = new FormData();
    body.append('file', file);
    const res = await fetch(`${authBase}/profile/image`, {
      method: 'POST',
      headers: { Authorization: `Bearer ${token}` },
      body,
    });

    const payload = await res.json();
    if (!res.ok) throw new Error(payload.error || 'Profile image update failed');
    mergeUser(payload.user);
    return payload.user;
  }

  // Sets the profile header from a file, or removes it when file is null.
  async function updateProfileHeader(file) {
    if (!token) throw new Error('Authentication required');

    let body;
    if (file) {
      body = new FormData();
      body.append('file', file);
    }
    const res = await fetch(`${authBase}/profile/header`, {
      method: file ? 'POST' : 'DELETE',
      headers: { Authorization: `Bearer ${token}` },
      body,
    });

    const payload = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(payload.error || payload.detail || 'Header update failed');
    mergeUser(payload.user);
    return payload.user;
  }

  return (
    <AuthContext.Provider value={{ token, user, authLoading, login, register, startSession, logout, forgotPassword, resetPassword, refreshUser, updateProfile, updateProfileImage, updateProfileHeader }}>
      {children}
    </AuthContext.Provider>
  );
}

export function useAuth() {
  return useContext(AuthContext);
}
