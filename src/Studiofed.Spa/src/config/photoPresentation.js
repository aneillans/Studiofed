export const PHOTO_DECORATOR_CLASSES = [
  'photo--dusk',
  'photo--forest',
  'photo--portrait',
  'photo--urban',
  'photo--mono',
  'photo--ocean',
  'photo--desert',
  'photo--bloom',
];

export const AVATAR_DECORATOR_CLASSES = [
  'photo--portrait',
  'photo--dusk',
  'photo--ocean',
  'photo--forest',
  'photo--mono',
];


export function getDecoratorClassByIndex(index, classPool = PHOTO_DECORATOR_CLASSES) {
  if (!classPool.length) return 'photo--mono';
  const safeIndex = Number.isFinite(index) ? Math.abs(Math.trunc(index)) : 0;
  return classPool[safeIndex % classPool.length];
}

export function getDecoratorClassBySeed(seed, classPool = PHOTO_DECORATOR_CLASSES) {
  if (!seed) return getDecoratorClassByIndex(0, classPool);
  let hash = 0;
  for (let i = 0; i < seed.length; i += 1) {
    hash += seed.charCodeAt(i);
  }
  return getDecoratorClassByIndex(hash, classPool);
}

