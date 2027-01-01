import { DAY, formatDate, formatFullDate } from '../utils/dates';

// A date in the reader's language, with the full date and time on hover. Nothing without a valid date.
export function FormattedDate({ value, options = DAY, className }) {
  const text = formatDate(value, options);
  return text ? <time className={className} dateTime={value} title={formatFullDate(value)}>{text}</time> : null;
}
