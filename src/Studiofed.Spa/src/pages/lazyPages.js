import { lazy } from 'react';
import { clearOnce, once } from '../storage';

const RELOADED = 'studiofed_page_reload';

// A page's script couldn't be loaded. ErrorBoundary has its own words for it.
export class PageLoadError extends Error {
  name = 'PageLoadError';
}

// After an update the server no longer has the scripts an open tab asks for, and reloading gets the new ones. Only once
// until a page has loaded, or a script that's really missing would reload for ever; and only if the server answers, as
// otherwise the browser would replace the app with its own error page.
async function reloadForUpdate() {
  const answer = await fetch('/', { method: 'HEAD', cache: 'no-store' }).catch(() => null);
  if (!answer?.ok || !once(RELOADED)) return false;
  window.location.reload();
  return true;
}

// React.lazy for a page's named export.
export function lazyPage(load, name) {
  return lazy(async () => {
    let module;
    try {
      module = await load();
    } catch (cause) {
      // Keeps the page loading while the browser reloads.
      if (await reloadForUpdate()) return new Promise(() => {});
      throw new PageLoadError(`${name} couldn't be loaded`, { cause });
    }
    clearOnce(RELOADED);
    return { default: module[name] };
  });
}

// Pages that most visitors never open, each loaded when it's first shown. The ones for looking at photos are in the
// main script.
const signUp = () => import('./SignUpPages');
const policies = () => import('./PolicyPages');

export const AdminPage = lazyPage(() => import('./AdminPage'), 'AdminPage');
export const UploadPage = lazyPage(() => import('./UploadPage'), 'UploadPage');
export const ProfilePage = lazyPage(() => import('./ProfilePage'), 'ProfilePage');
export const AuthorizePage = lazyPage(() => import('./AuthorizePage'), 'AuthorizePage');
export const ApplicationReplyPage = lazyPage(signUp, 'ApplicationReplyPage');
export const ConfirmEmailPage = lazyPage(signUp, 'ConfirmEmailPage');
export const ConfirmNewEmailPage = lazyPage(signUp, 'ConfirmNewEmailPage');
export const AboutPage = lazyPage(policies, 'AboutPage');
export const PolicyPage = lazyPage(policies, 'PolicyPage');
export const RulesPage = lazyPage(policies, 'RulesPage');
