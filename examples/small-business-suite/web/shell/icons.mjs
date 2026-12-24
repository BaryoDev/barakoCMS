import { html } from './ui.mjs';

// One stroke weight on a 24 grid. Paths only, so an icon takes the colour of the text beside it.
const PATHS = {
  hotel: 'M3 19V6M3 16h18v3M21 16v-3a3 3 0 0 0-3-3h-7v6M7 13.2a1.7 1.7 0 1 0 0-3.4 1.7 1.7 0 0 0 0 3.4',
  till: 'M5 11h14l1.5 8.5h-17zM8 11V4h8v7M11 7h2M8 15h.01M12 15h.01M16 15h.01',
  stock: 'M3.5 8 12 3.5 20.5 8v8.5L12 21l-8.5-4.5zM3.5 8 12 12.5 20.5 8M12 12.5V21',
  projects: 'M4 20h16M6 20V9l6-5 6 5v11M10 20v-6h4v6',
  books: 'M5 4h12a2 2 0 0 1 2 2v14H7a2 2 0 0 1-2-2zM5 18a2 2 0 0 1 2-2h12M9 8h6M9 11.5h4',
  reports: 'M4 20h16M7 20v-7M12 20V5M17 20v-11',
  setup: 'M4 7h9M17 7h3M4 17h3M11 17h9M15 9.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5M9 19.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5',
  plus: 'M12 5v14M5 12h14',
  minus: 'M5 12h14',
  close: 'M6 6l12 12M18 6 6 18',
  check: 'M5 12.5 10 17.5 19.5 7',
  warn: 'M12 4 2.8 20h18.4zM12 10v4.5M12 17.4h.01',
  info: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18M12 11v5M12 8h.01',
  clock: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18M12 7v5.2l3.2 2',
  dot: 'M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6',
  search: 'M10.5 17a6.5 6.5 0 1 0 0-13 6.5 6.5 0 0 0 0 13M15.5 15.5 20.5 20.5',
  left: 'M15 5l-7 7 7 7',
  right: 'M9 5l7 7-7 7',
  up: 'M5 15l7-7 7 7',
  down: 'M5 9l7 7 7-7',
  print: 'M7 9V4h10v5M7 17H4.5V9h15v8H17M7 14h10v6H7z',
  download: 'M12 4v11M7.5 11 12 15.5 16.5 11M4 20h16',
  copy: 'M9 9h11v11H9zM5 15H4V4h11v1',
  user: 'M12 11.5a3.8 3.8 0 1 0 0-7.6 3.8 3.8 0 0 0 0 7.6M4.5 20.5c.7-4 3.7-6 7.5-6s6.8 2 7.5 6',
  menu: 'M4 7h16M4 12h16M4 17h16',
  undo: 'M8 5 4 9l4 4M4 9h10a5.5 5.5 0 0 1 0 11H9',
  online: 'M7 18.5a4.5 4.5 0 0 1-.6-8.95 6 6 0 0 1 11.6 1.4 3.8 3.8 0 0 1-.5 7.55zM9.5 14l2 2 3.5-3.8',
  offline: 'M7 18.5a4.5 4.5 0 0 1-.6-8.95 6 6 0 0 1 2.1-3.05M11.5 5.3a6 6 0 0 1 6.5 5.65 3.8 3.8 0 0 1 2.3 5.75M4 4l16 16',
  calendar: 'M4 6h16v14H4zM4 10.5h16M8 3.5V8M16 3.5V8',
  edit: 'M4 20l1-4.5L16.5 4 20 7.5 8.5 19zM14 6.5 17.5 10',
  trash: 'M4 7h16M9 7V4h6v3M6.5 7l1 13h9l1-13M10 11v5.5M14 11v5.5',
  lock: 'M6 11h12v9H6zM8.5 11V8a3.5 3.5 0 0 1 7 0v3',
};

export const iconNames = Object.keys(PATHS);

export function Icon({ name, label, size = 20 }) {
  const about = label ? { role: 'img', 'aria-label': label } : { 'aria-hidden': 'true' };
  return html`<svg class="icon" width=${size} height=${size} viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"
    stroke-linecap="round" stroke-linejoin="round" focusable="false" ...${about}><path d=${PATHS[name] ?? PATHS.dot} /></svg>`;
}
