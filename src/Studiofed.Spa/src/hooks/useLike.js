import { setLiked } from '../api/likes';
import { useOptimisticToggle } from './useOptimisticToggle';

const LIKE = { mine: 'likedByMe', total: 'likeCount', save: setLiked };

// A post's like count and the viewer's own like.
export function useLike(post, token) {
  const { on, count, toggle } = useOptimisticToggle(post, token, LIKE);
  return { liked: on, count, toggle };
}
