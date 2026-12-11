// BlurHash decoding (https://blurha.sh): turns the short string the API sends with each image into a tiny
// blurred picture, shown while the image loads and in place of sensitive images until they're opened.
const CHARACTERS = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~';

function decode83(text) {
  let value = 0;
  for (const char of text) {
    const digit = CHARACTERS.indexOf(char);
    if (digit < 0) return NaN;
    value = value * 83 + digit;
  }
  return value;
}

const srgbToLinear = value => {
  const v = value / 255;
  return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
};

const linearToSrgb = value => {
  const v = Math.max(0, Math.min(1, value));
  return v <= 0.0031308 ? Math.trunc(v * 12.92 * 255 + 0.5) : Math.trunc((1.055 * v ** (1 / 2.4) - 0.055) * 255 + 0.5);
};

const signPow = (value, exponent) => Math.sign(value) * Math.abs(value) ** exponent;

// RGBA pixels for a width × height picture, or null when the hash isn't valid.
export function decodeBlurHash(hash, width, height) {
  if (typeof hash !== 'string' || hash.length < 6) return null;
  const sizeFlag = decode83(hash[0]);
  const numY = Math.floor(sizeFlag / 9) + 1;
  const numX = (sizeFlag % 9) + 1;
  if (Number.isNaN(sizeFlag) || hash.length !== 4 + 2 * numX * numY) return null;

  const maximum = (decode83(hash[1]) + 1) / 166;
  const dc = decode83(hash.substring(2, 6));
  if (Number.isNaN(maximum) || Number.isNaN(dc)) return null;
  const colors = [[srgbToLinear(dc >> 16), srgbToLinear((dc >> 8) & 255), srgbToLinear(dc & 255)]];
  for (let i = 1; i < numX * numY; i++) {
    const value = decode83(hash.substring(4 + i * 2, 6 + i * 2));
    if (Number.isNaN(value)) return null;
    colors.push([
      signPow((Math.floor(value / 361) - 9) / 9, 2) * maximum,
      signPow(((Math.floor(value / 19) % 19) - 9) / 9, 2) * maximum,
      signPow(((value % 19) - 9) / 9, 2) * maximum,
    ]);
  }

  const pixels = new Uint8ClampedArray(width * height * 4);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      let r = 0;
      let g = 0;
      let b = 0;
      for (let j = 0; j < numY; j++) {
        const cosY = Math.cos((Math.PI * y * j) / height);
        for (let i = 0; i < numX; i++) {
          const basis = Math.cos((Math.PI * x * i) / width) * cosY;
          const color = colors[i + j * numX];
          r += color[0] * basis;
          g += color[1] * basis;
          b += color[2] * basis;
        }
      }
      const p = 4 * (x + y * width);
      pixels[p] = linearToSrgb(r);
      pixels[p + 1] = linearToSrgb(g);
      pixels[p + 2] = linearToSrgb(b);
      pixels[p + 3] = 255;
    }
  }
  return pixels;
}

const cache = new Map();

// A PNG data URL of the hash (32 × 32, stretched by CSS), cached; null when the hash isn't valid.
export function blurHashUrl(hash) {
  if (!hash) return null;
  if (cache.has(hash)) return cache.get(hash);
  let url = null;
  const pixels = decodeBlurHash(hash, 32, 32);
  if (pixels && typeof document !== 'undefined') {
    const canvas = document.createElement('canvas');
    canvas.width = 32;
    canvas.height = 32;
    const context = canvas.getContext('2d');
    if (context) {
      context.putImageData(new ImageData(pixels, 32, 32), 0, 0);
      url = canvas.toDataURL();
    }
  }
  if (cache.size > 500) cache.clear();
  cache.set(hash, url);
  return url;
}
