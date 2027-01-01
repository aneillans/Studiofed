import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState } from 'react';
import { request } from '../api/request';
import { endLeftoverSessions, endSession } from '../utils/endSession';
import { getStored, removeStored, setStored } from '../storage';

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

export function isRestrictedVisibility(visibility) {
  return visibility === 'FollowersOnly' || visibility === 'Private';
}

export function formatVisibility(visibility) {
  return visibility === 'FollowersOnly' ? 'Followers' : visibility || 'Public';
}

const AuthContext = createContext(null);

// Waits between attempts to load the account when the server doesn't answer properly; the last one repeats.
const RETRY_DELAYS_MS = [2000, 5000, 10000, 30000];
// How long each attempt waits for an answer: longer after a failure, so a slow connection gets there in the end.
const ACCOUNT_TIMEOUTS_MS = [10000, 20000, 30000];
// The entry for the number of failures so far; the last one repeats.
const step = (list, failures) => list[Math.min(failures, list.length - 1)];
const ACCOUNT_FAILED = 'Your account couldn’t be loaded.';

export function AuthProvider({ children }) {
  const [token, setToken] = useState(() => getStored('studiofed_token') || '');
  const [user, setUser] = useState(null);
  const [authLoading, setAuthLoading] = useState(false);
  // The last attempt to load the account failed for a reason other than the session having ended.
  const [authFailed, setAuthFailed] = useState(false);
  const [authAttempt, setAuthAttempt] = useState(0);
  // How many times the account has loaded after failing to: pages use it to repeat loads that failed meanwhile.
  const [recoveries, setRecoveries] = useState(0);
  // Failed attempts since the account last loaded.
  const failuresRef = useRef(0);
  // Goes up when something here has just updated the user, so an answer asked for before that isn't used over it.
  const updatesRef = useRef(0);

  const authBase = useMemo(() => getAuthBase(), []);

  const fetchCurrentUser = useCallback(async (activeToken, failures = 0) => {
    try {
      return await request('/auth/me', { token: activeToken, signal: AbortSignal.timeout(step(ACCOUNT_TIMEOUTS_MS, failures)) });
    } catch (err) {
      const error = new Error(err.status === 401 ? 'Session expired' : ACCOUNT_FAILED);
      error.status = err.status;
      throw error;
    }
  }, []);

  // The account as it is now: asks again if it was updated here while the answer was on its way.
  const fetchLatestUser = useCallback(async (activeToken, failures) => {
    let updates;
    let payload;
    do {
      updates = updatesRef.current;
      payload = await fetchCurrentUser(activeToken, failures);
    } while (updatesRef.current !== updates);
    return payload;
  }, [fetchCurrentUser]);

  useEffect(() => {
    let mounted = true;
    let retryTimer;

    async function loadMe() {
      if (!token) {
        setUser(null);
        setAuthFailed(false);
        return;
      }
      setAuthLoading(true);
      try {
        const payload = await fetchLatestUser(token, failuresRef.current);
        if (mounted) {
          setUser(payload);
          setAuthFailed(false);
          if (failuresRef.current > 0) setRecoveries(n => n + 1);
          failuresRef.current = 0;
        }
      } catch (err) {
        if (!mounted) return;
        if (err.status === 401) {
          // Another tab may have signed in again since this one read the token: use that session, don't remove it.
          const saved = getStored('studiofed_token') || '';
          if (saved === token) removeStored('studiofed_token');
          setToken(saved === token ? '' : saved);
          setUser(null);
        } else {
          // Only a 401 says the session is over. Anything else (a restart, a dropped connection) is tried again.
          setAuthFailed(true);
          retryTimer = setTimeout(loadMe, step(RETRY_DELAYS_MS, failuresRef.current));
          failuresRef.current += 1;
        }
      } finally {
        if (mounted) setAuthLoading(false);
      }
    }

    loadMe();
    return () => {
      mounted = false;
      clearTimeout(retryTimer);
    };
  }, [fetchLatestUser, token, authAttempt]);

  // Sessions signed out of while the server couldn't be reached: tried again now, when the network is back, and every
  // minute, as the server being down doesn't show as being offline.
  useEffect(() => {
    const retry = () => { endLeftoverSessions(authBase); };
    retry();
    window.addEventListener('online', retry);
    const timer = setInterval(retry, 60_000);
    return () => {
      window.removeEventListener('online', retry);
      clearInterval(timer);
    };
  }, [authBase]);

  // Tries to load the account now rather than at the next automatic attempt.
  const retryAuth = useCallback(() => setAuthAttempt(n => n + 1), []);

  // For when the server refused a token while loading something in the background, such as an image: checks the session,
  // which signs out here if it has ended. Once for each token, however many images say so.
  const refusedRef = useRef('');
  const reportRefused = useCallback((refused) => {
    if (!refused || refusedRef.current === refused) return;
    refusedRef.current = refused;
    retryAuth();
  }, [retryAuth]);

  // There is a saved session, but its account hasn't loaded yet.
  const sessionPending = Boolean(token) && !user;

  function saveToken(t) {
    setStored('studiofed_token', t);
    setToken(t);
  }

  function logout() {
    // End the session on the server too, so a copied token stops working. Signing out here doesn't wait for it, and
    // it's tried again later if the server can't be reached.
    if (token) endSession(authBase, token);
    removeStored('studiofed_token');
    setToken('');
    setUser(null);
  }

  async function login(usernameOrEmail, password) {
    let payload;
    try {
      payload = await request('/auth/login', { method: 'POST', body: { usernameOrEmail, password } });
    } catch (error) {
      // code says why a sign-up can't sign in yet: email_unconfirmed, pending_approval or awaiting_info; or
      // two_factor_required, with the challenge, methods and passkeyOptions for the second step.
      if (error.code === 'two_factor_required') {
        const { challenge, methods, passkeyOptions } = error.payload;
        error.secondFactor = { challenge, methods: methods || [], passkeyOptions: passkeyOptions || null };
      }
      throw error;
    }
    saveToken(payload.token);
    setUser(payload.user);
    return payload.user;
  }

  // Resolves to the API's status: 'signed-in' (and signs in), 'confirm-email' or 'pending-approval'.
  async function register({ username, email, password, inviteCode, reason, agreement }) {
    const payload = await request('/auth/register', {
      method: 'POST',
      body: { username, email, password, inviteCode: inviteCode || null, reason: reason || null, agreement: Boolean(agreement) },
    });
    if (payload.status === 'signed-in') startSession(payload.token, payload.user);
    return payload.status;
  }

  // Signs in with a session the API has just issued (after sign-up or email confirmation).
  function startSession(newToken, newUser) {
    saveToken(newToken);
    setUser(newUser);
  }

  const forgotPassword = usernameOrEmail => request('/auth/forgot-password', { method: 'POST', body: { usernameOrEmail } });

  const resetPassword = (resetToken, newPassword) => request('/auth/reset-password', { method: 'POST', body: { token: resetToken, newPassword } });

  // Loads the account again after something about it changed. If that fails the change has still been made, so it
  // isn't reported as an error: the background attempts take over.
  async function refreshUser() {
    if (!token) {
      setUser(null);
      return;
    }

    try {
      const payload = await fetchLatestUser(token);
      updatesRef.current += 1;
      setUser(payload);
    } catch {
      retryAuth();
    }
  }

  // Sends only the fields given: email, displayName, summary, manuallyApprovesFollowers.
  async function updateProfile(fields) {
    if (!token) throw new Error('Authentication required');

    const payload = await request('/profile', { method: 'PUT', token, body: fields });
    mergeUser(payload.user);
    return payload.user;
  }

  // The profile endpoints answer with the profile, which lacks parts of the signed-in user (movedToUri,
  // twoFactorRequired...), so it updates the user rather than replacing it.
  function mergeUser(profile) {
    updatesRef.current += 1;
    setUser((current) => (current ? { ...current, ...profile } : profile));
  }

  async function updateProfileImage(file) {
    if (!token) throw new Error('Authentication required');

    const body = new FormData();
    body.append('file', file);
    const payload = await request('/profile/image', { method: 'POST', token, body });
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
    const payload = await request('/profile/header', { method: file ? 'POST' : 'DELETE', token, body });
    mergeUser(payload.user);
    return payload.user;
  }

  return (
    <AuthContext.Provider value={{ token, user, authLoading, authFailed, sessionPending, recoveries, retryAuth, reportRefused, login, register, startSession, logout, forgotPassword, resetPassword, refreshUser, updateProfile, updateProfileImage, updateProfileHeader }}>
      {children}
    </AuthContext.Provider>
  );
}

export function useAuth() {
  return useContext(AuthContext);
}
