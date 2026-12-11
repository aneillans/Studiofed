// The package is ESM ("type": "module"); this marks dist/cjs as CommonJS so require() loads it.
import { writeFileSync } from 'node:fs';
writeFileSync(new URL('../dist/cjs/package.json', import.meta.url), JSON.stringify({ type: 'commonjs' }) + '\n');
