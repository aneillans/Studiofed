import { Component } from 'react';
import { webVersion } from '../api/instance';

// Shown in place of something that broke while rendering, so the rest of the app carries on. Uses no router or context,
// as those may be what broke. A change of resetKey (the page's address, say) tries again. The error itself is logged and
// reported by reactErrorHandlers in telemetry.js.
export class ErrorBoundary extends Component {
  state = { error: null, resetKey: this.props.resetKey };

  static getDerivedStateFromError(error) {
    return { error: error ?? new Error('Nothing was given') };
  }

  static getDerivedStateFromProps({ resetKey }, state) {
    return resetKey === state.resetKey ? null : { error: null, resetKey };
  }

  render() {
    if (!this.state.error) return this.props.children;
    const notLoaded = this.state.error.name === 'PageLoadError';
    return (
      <main className="crash">
        <div role="alert">
          <h1 className="crash__title">{notLoaded ? 'This page couldn’t be loaded' : 'Something went wrong'}</h1>
          <p>{notLoaded ? 'Check your connection, then reload.' : 'This page couldn’t be shown. Reloading may fix it.'}</p>
        </div>
        <div className="crash__actions">
          <button className="btn btn--primary" type="button" onClick={() => window.location.reload()}>Reload</button>
          <a className="btn" href="/">Go to the home page</a>
        </div>
        <p className="crash__version">If it keeps happening, tell whoever runs this server. Web app version {webVersion()}.</p>
      </main>
    );
  }
}
