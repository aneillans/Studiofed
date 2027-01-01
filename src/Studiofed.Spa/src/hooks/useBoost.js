import { setBoosted } from '../api/boosts';
import { useOptimisticToggle } from './useOptimisticToggle';

const BOOST = { mine: 'boostedByMe', total: 'boostCount', save: setBoosted };

// A post's boost count and the viewer's own boost.
export function useBoost(post, token) {
  const { on, count, toggle } = useOptimisticToggle(post, token, BOOST);
  return { boosted: on, count, toggle };
}
