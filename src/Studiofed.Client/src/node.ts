import { readFile } from 'node:fs/promises';
import { basename, extname } from 'node:path';
import type { ImageInput } from './types.js';

const TYPES: Record<string, string> = {
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.png': 'image/png',
  '.webp': 'image/webp',
  '.gif': 'image/gif',
  '.avif': 'image/avif',
  '.heic': 'image/heic',
  '.heif': 'image/heif',
  '.tif': 'image/tiff',
  '.tiff': 'image/tiff',
  '.mp4': 'video/mp4',
  '.m4v': 'video/mp4',
  '.mov': 'video/quicktime',
  '.webm': 'video/webm',
};

/** Reads an image from disk for `posts.create`: `images: [await imageFromPath('sunset.jpg', { altText: '…' })]`. */
export async function imageFromPath(path: string, options: { altText?: string; type?: string } = {}): Promise<ImageInput> {
  const data = await readFile(path);
  const type = options.type ?? TYPES[extname(path).toLowerCase()];
  return {
    data: new Uint8Array(data.buffer, data.byteOffset, data.byteLength),
    filename: basename(path),
    ...(type ? { type } : {}),
    ...(options.altText !== undefined ? { altText: options.altText } : {}),
  };
}
