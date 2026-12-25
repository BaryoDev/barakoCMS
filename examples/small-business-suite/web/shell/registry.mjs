// The parts of the menu, in the order they are shown.
const KNOWN = {
  hotel: { title: 'Hotel', icon: 'hotel', order: 10 },
  pos: { title: 'Till', icon: 'till', order: 20 },
  inventory: { title: 'Stock', icon: 'stock', order: 30 },
  construction: { title: 'Projects', icon: 'projects', order: 40 },
  books: { title: 'Books', icon: 'books', order: 50 },
  reports: { title: 'Reports', icon: 'reports', order: 60 },
  setup: { title: 'Setup', icon: 'setup', order: 70 },
};
const SEES_ALL = ['owner', 'admin', 'superadmin'];
const ALWAYS = ['reports', 'setup'];
const NAME = /^[a-z0-9]+(-[a-z0-9]+)*$/;

const plainRole = (role) => String(role ?? '').toLowerCase().replace(/[^a-z0-9]/g, '');

export function makeRegistry() {
  const parts = new Map();

  function registerPart({ id, title, icon, order, for: users, screens = [] }) {
    if (!NAME.test(id)) throw new Error(`Part id "${id}" may hold only small letters, digits and single hyphens.`);
    const part = parts.get(id) ?? { id, title: id, icon: 'dot', order: 100, ...KNOWN[id], screens: [] };
    if (title) part.title = title;
    if (icon) part.icon = icon;
    if (order !== undefined) part.order = order;
    for (const screen of screens) {
      const route = screen.id.startsWith(`${id}-`) ? screen.id : `${id}-${screen.id}`;
      if (!NAME.test(route)) throw new Error(`Screen id "${screen.id}" may hold only small letters, digits and single hyphens.`);
      if (typeof screen.component !== 'function') throw new Error(`Screen "${route}" has no component.`);
      if (findScreen(route) || part.screens.some((s) => s.route === route)) throw new Error(`Screen "${route}" is registered twice.`);
      part.screens.push({ order: 50, for: users, ...screen, route, part: id });
    }
    part.screens.sort((a, b) => a.order - b.order);
    parts.set(id, part);
    return part;
  }

  const findScreen = (route) => [...parts.values()].flatMap((p) => p.screens).find((s) => s.route === route) ?? null;

  const isUsed = (screen, only) => !only || !screen.for || [screen.for].flat().some((id) => only.includes(id));

  /** A screen may have another name (`beside: { pos: 'Desk shift' }`) or no place in the menu (`notBeside: 'hotel'`) in a business that also uses that part. */
  const uses = (only, id) => !only || only.includes(id);
  const nameBeside = ({ beside = {}, title }, only) => Object.entries(beside).find(([id]) => uses(only, id))?.[1] ?? title;
  const inMenu = (screen, roles, only) => !screen.hidden && mayOpen(screen, roles) && isUsed(screen, only) && !(screen.notBeside && uses(only, screen.notBeside));

  /** only: the ids of the parts a business uses, or nothing for all of them. Reports and Setup show what those parts put there. */
  function visibleParts(roles, only) {
    return [...parts.values()]
      .filter((part) => !only || only.includes(part.id) || ALWAYS.includes(part.id))
      .map((part) => ({ ...part, screens: part.screens.filter((s) => inMenu(s, roles, only)).map((s) => ({ ...s, title: nameBeside(s, only) })) }))
      .filter((part) => part.screens.length > 0)
      .sort((a, b) => a.order - b.order);
  }

  return { registerPart, findScreen, visibleParts, parts: () => [...parts.values()] };
}

export function mayOpen(screen, roles) {
  const held = [roles].flat().map(plainRole);
  if (!screen.roles?.length || held.some((r) => SEES_ALL.includes(r))) return true;
  return screen.roles.some((r) => held.includes(plainRole(r)));
}

export const registry = makeRegistry();
export const { registerPart, findScreen, visibleParts } = registry;
