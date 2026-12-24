import { storage } from './storage.mjs';

const root = () => document.documentElement;
const CHOICES = ['light', 'dark'];

/** 'device', 'light' or 'dark'. A page that shows this one in a frame may set data-theme itself; that counts as the choice. */
export const themeNow = () => (CHOICES.includes(root().dataset.theme) ? root().dataset.theme : 'device');

export function setTheme(theme) {
  if (CHOICES.includes(theme)) { root().dataset.theme = theme; storage.set('theme', theme); return; }
  delete root().dataset.theme;
  storage.remove('theme');
}
