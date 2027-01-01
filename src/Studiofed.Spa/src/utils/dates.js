export const DAY = { day: 'numeric', month: 'long', year: 'numeric' };
export const SHORT_DAY = { day: 'numeric', month: 'short', year: 'numeric' };
export const MONTH = { month: 'long', year: 'numeric' };
const FULL = { weekday: 'long', ...DAY, hour: '2-digit', minute: '2-digit', timeZoneName: 'short' };

// A date in the browser's own language and time zone; the date and time unless options say otherwise. Empty without a
// valid date.
export function formatDate(value, options) {
  const date = value ? new Date(value) : null;
  return date && !Number.isNaN(date.getTime()) ? date.toLocaleString(undefined, options) : '';
}

export function formatFullDate(value) {
  return formatDate(value, FULL);
}
