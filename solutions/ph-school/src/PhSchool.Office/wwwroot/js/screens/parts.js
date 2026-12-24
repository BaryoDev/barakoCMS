import { button, h } from '../dom.js';

// The parts of a screen, as buttons under its title. The open part is kept in the tab's history.
export const partButtons = (office, screen, parts, open) => h('div.sub', { role: 'group', 'aria-label': 'Parts' },
  parts.map(p => button(p.label, () => office.go(screen, { part: p.id }), { 'aria-current': p.id === open.id ? 'true' : null, 'data-part': p.id })));
