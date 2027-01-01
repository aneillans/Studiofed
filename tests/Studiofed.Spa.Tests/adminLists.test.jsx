import { describe, expect, it } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { useOpsList } from '../../src/Studiofed.Spa/src/hooks/useOps';
import { AuthProvider } from '../../src/Studiofed.Spa/src/contexts/AuthContext';
import { held, json, serve } from './helpers';

describe('admin lists', () => {
  const list = props => renderHook(({ path, refreshKey }) => useOpsList(path, refreshKey), { wrapper: AuthProvider, initialProps: { refreshKey: 0, ...props } });

  it('shows only the list asked for last', async () => {
    const queued = held();
    serve([['/ops/outbound?state=queued', queued.promise], ['/ops/outbound?state=dead', json([{ id: 'dead' }])]]);
    const { result, rerender } = list({ path: '/outbound?state=queued' });
    rerender({ path: '/outbound?state=dead', refreshKey: 0 });
    await waitFor(() => expect(result.current.rows).toEqual([{ id: 'dead' }]));
    await queued.send(json([{ id: 'queued' }]));
    expect(result.current.rows).toEqual([{ id: 'dead' }]);
  });

  it('clears the old rows at once, but not for a refresh', async () => {
    const next = held();
    const refresh = held();
    let asked = 0;
    serve([['/ops/a', () => (asked++ ? refresh.promise : json(['one']))], ['/ops/b', next.promise]]);
    const { result, rerender } = list({ path: '/a' });
    await waitFor(() => expect(result.current.rows).toEqual(['one']));
    rerender({ path: '/a', refreshKey: 1 });
    expect(result.current.rows).toEqual(['one']);
    rerender({ path: '/b', refreshKey: 1 });
    expect(result.current.rows).toBeNull();
    await next.send(json(['two']));
    expect(result.current.rows).toEqual(['two']);
  });

  it('runs one load at a time, and once more for what was asked meanwhile', async () => {
    const first = held();
    const calls = serve([['/ops/a', () => (calls.filter(c => c.path === '/ops/a').length === 1 ? first.promise : json(['after']))]]);
    const { result, rerender } = list({ path: '/a' });
    rerender({ path: '/a', refreshKey: 1 });
    rerender({ path: '/a', refreshKey: 2 });
    act(() => { result.current.reload(); });
    expect(calls.filter(c => c.path === '/ops/a')).toHaveLength(1);
    await first.send(json(['before']));
    await waitFor(() => expect(result.current.rows).toEqual(['after']));
    expect(calls.filter(c => c.path === '/ops/a')).toHaveLength(2);
  });
});
