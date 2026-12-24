// The parts to load. Written as plain imports so that sw.js can follow them and keep each one for offline use.
export const parts = {
  hotel: () => import('./hotel/index.mjs'),
  pos: () => import('./pos/index.mjs'),
  inventory: () => import('./inventory/index.mjs'),
  construction: () => import('./construction/index.mjs'),
  books: () => import('./books/index.mjs'),
};
