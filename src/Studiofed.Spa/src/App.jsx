import { BrowserRouter, Navigate, Route, Routes, useLocation } from 'react-router-dom';
import { AuthProvider } from './contexts/AuthContext';
import { BrandingProvider } from './contexts/BrandingContext';
import { ToastProvider } from './contexts/ToastContext';
import { IconSprite } from './components/IconSprite';
import { ErrorBoundary } from './components/ErrorBoundary';
import { AppShell } from './components/AppShell';
import { HomePage } from './pages/HomePage';
import { FeedPage } from './pages/FeedPage';
import { ExplorePage } from './pages/ExplorePage';
import { PhotoPage } from './pages/PhotoPage';
import { ProfilePage } from './pages/ProfilePage';
import { UploadPage } from './pages/UploadPage';
import { AdminPage } from './pages/AdminPage';
import { PublicProfilePage } from './pages/PublicProfilePage';
import { AlbumPage } from './pages/AlbumPage';
import { AuthPage } from './pages/AuthPage';
import { AuthorizePage } from './pages/AuthorizePage';
import { ApplicationReplyPage, ConfirmEmailPage, ConfirmNewEmailPage } from './pages/SignUpPages';
import { AboutPage, PolicyPage, RulesPage } from './pages/PolicyPages';

function ShellRoutes() {
  const { pathname } = useLocation();
  return (
    <AppShell>
      <ErrorBoundary resetKey={pathname}>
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
      </ErrorBoundary>
    </AppShell>
  );
}

export function App() {
  return (
    <BrowserRouter>
      <AuthProvider>
        <BrandingProvider>
          <IconSprite />
          <ToastProvider>
            <Routes>
              <Route path="/auth" element={<AuthPage />} />
              <Route path="/oauth/authorize" element={<AuthorizePage />} />
              <Route path="/invite/:code" element={<AuthPage />} />
              <Route path="/confirm-email" element={<ConfirmEmailPage />} />
              <Route path="/confirm-new-email" element={<ConfirmNewEmailPage />} />
              <Route path="/join/reply" element={<ApplicationReplyPage />} />
              <Route path="/*" element={<ShellRoutes />} />
            </Routes>
          </ToastProvider>
        </BrandingProvider>
      </AuthProvider>
    </BrowserRouter>
  );
}
