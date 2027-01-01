import { Suspense, useState } from 'react';
import { useFocusOnNavigation } from './hooks/useFocusOnNavigation';
import { Navigate, Route, RouterProvider, Routes, createBrowserRouter, useLocation, useRouteError } from 'react-router-dom';
import { AuthProvider } from './contexts/AuthContext';
import { BrandingProvider } from './contexts/BrandingContext';
import { ToastProvider } from './contexts/ToastContext';
import { IconSprite } from './components/IconSprite';
import { ErrorBoundary } from './components/ErrorBoundary';
import { AppShell } from './components/AppShell';
import { PageLoading } from './components/PageLoading';
import { HomePage } from './pages/HomePage';
import { FeedPage } from './pages/FeedPage';
import { ExplorePage } from './pages/ExplorePage';
import { PhotoPage } from './pages/PhotoPage';
import { PublicProfilePage } from './pages/PublicProfilePage';
import { AlbumPage } from './pages/AlbumPage';
import { AuthPage } from './pages/AuthPage';
import {
  AboutPage, AdminPage, ApplicationReplyPage, AuthorizePage, ConfirmEmailPage, ConfirmNewEmailPage, PolicyPage, ProfilePage, RulesPage, UploadPage,
} from './pages/lazyPages';

function ShellRoutes() {
  const { pathname } = useLocation();
  return (
    <AppShell>
      <ErrorBoundary resetKey={pathname}>
        <Suspense fallback={<PageLoading />}>
          <Routes>
            <Route path="/" element={<HomePage />} />
            <Route path="/feed" element={<FeedPage />} />
            <Route path="/explore" element={<ExplorePage />} />
            <Route path="/photo/:id" element={<PhotoPage />} />
            <Route path="/remote/:id" element={<PhotoPage remote />} />
            <Route path="/profile" element={<ProfilePage />} />
            <Route path="/upload" element={<UploadPage />} />
            <Route path="/admin" element={<AdminPage />} />
            <Route path="/about" element={<AboutPage />} />
            <Route path="/rules" element={<RulesPage />} />
            <Route path="/privacy-policy" element={<PolicyPage slug="privacy-policy" />} />
            <Route path="/terms-of-service" element={<PolicyPage slug="terms-of-service" />} />
            {/* Pixelfed's and Mastodon's older addresses for the same pages. */}
            <Route path="/site/privacy" element={<Navigate to="/privacy-policy" replace />} />
            <Route path="/site/terms" element={<Navigate to="/terms-of-service" replace />} />
            <Route path="/site/kb/community-guidelines" element={<Navigate to="/rules" replace />} />
            <Route path="/terms" element={<Navigate to="/terms-of-service" replace />} />
            <Route path="/privacy" element={<Navigate to="/privacy-policy" replace />} />
            {/* /@username and /username: the app's own pages above take precedence. */}
            <Route path="/:handle" element={<PublicProfilePage />} />
            <Route path="/:handle/albums/:id" element={<AlbumPage />} />
            <Route path="*" element={<Navigate to="/" replace />} />
          </Routes>
        </Suspense>
      </ErrorBoundary>
    </AppShell>
  );
}

function Root() {
  useFocusOnNavigation(useLocation().pathname);
  return (
    <AuthProvider>
      <BrandingProvider>
        <IconSprite />
        <ToastProvider>
          <Suspense fallback={<PageLoading />}>
            <Routes>
              <Route path="/auth" element={<AuthPage />} />
              <Route path="/oauth/authorize" element={<AuthorizePage />} />
              <Route path="/invite/:code" element={<AuthPage />} />
              <Route path="/confirm-email" element={<ConfirmEmailPage />} />
              <Route path="/confirm-new-email" element={<ConfirmNewEmailPage />} />
              <Route path="/join/reply" element={<ApplicationReplyPage />} />
              <Route path="/*" element={<ShellRoutes />} />
            </Routes>
          </Suspense>
        </ToastProvider>
      </BrandingProvider>
    </AuthProvider>
  );
}

// What no boundary inside the app caught goes on to the one around it (main.jsx), not to the router's own page.
function PassOn() {
  throw useRouteError();
}

export function App() {
  // The routes are in Root and ShellRoutes. This kind of router is what lets a page hold up leaving it (useBlocker).
  const [router] = useState(() => createBrowserRouter([{ path: '*', element: <Root />, errorElement: <PassOn /> }]));
  // Without transitions, so a page that's still loading shows that, instead of the last page staying as if nothing was clicked.
  return <RouterProvider router={router} useTransitions={false} />;
}
