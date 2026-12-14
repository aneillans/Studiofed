import { Link } from 'react-router-dom';
import '../styles/policy-pages.css';

// The server's about page, rules and policies, linked from the rail, the home page footer and the sign-in page.
export function PolicyLinks({ className = '' }) {
  return (
    <nav className={`policy-links ${className}`.trim()} aria-label="Server policies">
      <Link to="/about">About</Link>
      <Link to="/rules">Rules</Link>
      <Link to="/privacy-policy">Privacy</Link>
      <Link to="/terms-of-service">Terms</Link>
    </nav>
  );
}
