import { describe, expect, it, vi } from 'vitest';
import { render } from '@testing-library/react';
import { FormattedDate } from '../../src/Studiofed.Spa/src/components/FormattedDate';
import { formatDate } from '../../src/Studiofed.Spa/src/utils/dates';

const POSTED = '2026-03-09T12:00:00Z';

// As a browser set to this language would: it's used when no locale is asked for.
function browserIn(language) {
  const original = Date.prototype.toLocaleString;
  vi.spyOn(Date.prototype, 'toLocaleString').mockImplementation(function (locale, options) {
    return original.call(this, locale ?? language, options);
  });
}

describe('dates', () => {
  it.each([['en-GB', '9 March 2026'], ['de-DE', '9. März 2026'], ['en-US', 'March 9, 2026']])('are written for the browser’s language, %s', (language, expected) => {
    browserIn(language);
    const { container } = render(<FormattedDate value={POSTED} />);
    const time = container.querySelector('time');
    expect(time.textContent).toBe(expected);
    expect(time.getAttribute('datetime')).toBe(POSTED);
    expect(time.title).toContain('2026');
  });

  it.each([null, undefined, '', 'nonsense'])('show nothing for %s', value => {
    expect(render(<FormattedDate value={value} />).container.innerHTML).toBe('');
    expect(formatDate(value)).toBe('');
  });
});
