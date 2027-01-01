import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { shapes } from './out/types.js';

test('the types have the fields the server sends', async () => {
  const sent = JSON.parse(await readFile(new URL('./shapes.json', import.meta.url), 'utf8'));
  assert.deepEqual(Object.keys(shapes).sort(), Object.keys(sent).sort());
  for (const [name, fields] of Object.entries(sent)) assert.deepEqual(Object.keys(shapes[name]).sort(), fields, name);
});
