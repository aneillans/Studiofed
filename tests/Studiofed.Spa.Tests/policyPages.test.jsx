import { describe, expect, it } from 'vitest';
import { fireEvent, screen } from '@testing-library/react';
import { Link, Route, Routes } from 'react-router-dom';
import { PolicyPage } from '../../src/Studiofed.Spa/src/pages/PolicyPages';
import { held, json, renderPage, serve } from './helpers';

const policy = title => ({ title, html: `<p>${title} text</p>`, updatedUtc: null, effectiveDate: null, changelog: null });

describe('policy pages', () => {
  const pages = (
    <>
      <Link to="/terms-of-service">Go to terms</Link>
      <Routes>
        <Route path="/privacy-policy" element={<PolicyPage slug="privacy-policy" />} />
        <Route path="/terms-of-service" element={<PolicyPage slug="terms-of-service" />} />
      </Routes>
    </>
  );

  it('shows the page of the address, whichever answer is last', async () => {
    const privacy = held();
    serve([['/instance/privacy-policy', privacy.promise], ['/instance/terms-of-service', json(policy('Our terms'))]]);
    renderPage(pages, { at: '/privacy-policy' });
    fireEvent.click(screen.getByText('Go to terms'));
    await screen.findByText('Our terms text');
    await privacy.send(json(policy('Our privacy')));
    expect(screen.getByText('Our terms text')).toBeTruthy();
    expect(screen.queryByText('Our privacy text')).toBeNull();
  });

  it('doesn’t leave one page’s error on the next', async () => {
    serve([['/instance/privacy-policy', json({ error: 'Privacy is broken.' }, 500)], ['/instance/terms-of-service', json(policy('Our terms'))]]);
    renderPage(pages, { at: '/privacy-policy' });
    await screen.findByText('Privacy is broken.');
    fireEvent.click(screen.getByText('Go to terms'));
    await screen.findByText('Our terms text');
    expect(screen.queryByText('Privacy is broken.')).toBeNull();
  });
});
