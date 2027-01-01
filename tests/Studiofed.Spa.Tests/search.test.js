import { describe, expect, it } from 'vitest';
import { matchesSearch, searchTarget } from '../../src/Studiofed.Spa/src/utils/search';

describe('search box', () => {
  it('opens a tag or a profile', () => {
    expect(searchTarget('#Birds')).toBe('/explore?tag=birds');
    expect(searchTarget('@ada@example.social')).toBe('/@ada@example.social');
    expect(searchTarget('birds')).toBeNull();
  });

  it('matches captions, authors and tags', () => {
    const post = { caption: 'Low tide', username: 'ada', displayName: 'Ada L', tags: ['coast'] };
    expect(matchesSearch(post, 'TIDE')).toBe(true);
    expect(matchesSearch(post, '#coast')).toBe(true);
    expect(matchesSearch(post, 'mountain')).toBe(false);
  });
});
