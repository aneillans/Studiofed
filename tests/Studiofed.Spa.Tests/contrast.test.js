import { expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const css = readFileSync(join(import.meta.dirname, '../../src/Studiofed.Spa/src/styles/app.css'), 'utf8');

// WCAG's relative luminance of a design token written as oklch(L% C H).
function luminance(token) {
  const [, l, c, h] = css.match(new RegExp(`--${token}: oklch\\(([\\d.]+)% ([\\d.]+) ([\\d.]+)\\)`)).map(Number);
  const a = c * Math.cos(h * Math.PI / 180);
  const b = c * Math.sin(h * Math.PI / 180);
  const L = (l / 100 + 0.3963377774 * a + 0.2158037573 * b) ** 3;
  const M = (l / 100 - 0.1055613458 * a - 0.0638541728 * b) ** 3;
  const S = (l / 100 - 0.0894841775 * a - 1.291485548 * b) ** 3;
  const rgb = [
    4.0767416621 * L - 3.3077115913 * M + 0.2309699292 * S,
    -1.2684380046 * L + 2.6097574011 * M - 0.3413193965 * S,
    -0.0041960863 * L - 0.7034186147 * M + 1.707614701 * S,
  ].map(x => Math.min(1, Math.max(0, x)));
  return 0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2];
}

it.each(['fg', 'muted', 'faint'].flatMap(text => ['bg', 'surface', 'surface-2'].map(on => [text, on])))('--%s can be read on --%s (WCAG AA)', (text, on) => {
  expect((luminance(text) + 0.05) / (luminance(on) + 0.05)).toBeGreaterThanOrEqual(4.5);
});
