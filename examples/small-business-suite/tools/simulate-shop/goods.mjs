// What the shop sells and who it deals with, made up from chance. Prices in centavos, costs in ten-thousandths of a peso.

const KINDS = [
  { category: 'Rice and sugar', unit: 'kilo', low: 4500, high: 14000, isExempt: true, isBasic: true, sack: 25, names: ['Rice, regular', 'Rice, well milled', 'Rice, glutinous', 'Mung beans', 'Corn grits'] },
  { category: 'Canned goods', unit: 'can', low: 2100, high: 9800, isBasic: true, sack: 48, names: ['Sardines', 'Corned beef', 'Tuna flakes', 'Meat loaf', 'Evaporated milk'] },
  { category: 'Drinks', unit: 'bottle', low: 1200, high: 9000, sack: 24, names: ['Cola', 'Water', 'Beer', 'Orange juice', 'Iced tea'] },
  { category: 'Snacks', unit: 'pack', low: 700, high: 5600, sack: 20, names: ['Crackers', 'Cookies', 'Peanuts', 'Wafers', 'Hard candy'] },
  { category: 'Medicine', unit: 'tablet', low: 333, high: 6720, isMedicine: true, names: ['Paracetamol', 'Cetirizine', 'Vitamin C', 'Antacid', 'Cough syrup'] },
  { category: 'Household', unit: 'piece', low: 900, high: 45000, sack: 12, names: ['Bar soap', 'Bleach', 'Light bulb', 'Batteries', 'Broom'] },
  { category: 'Fresh', unit: 'kilo', low: 6000, high: 38000, isExempt: true, names: ['Onion', 'Garlic', 'Dried fish', 'Carrots', 'Ginger'] },
];
const SERVICES = [['Photocopy', 'page', 300, 8000], ['Phone charging', 'hour', 1000, 15000]];

/** { items, packs }: about `count` items, some of them sold in a larger unit too, and three packs that are opened to sell by the piece. */
export function makeGoods(chance, count) {
  const items = Array.from({ length: count }, (_, i) => {
    const kind = KINDS[i % KINDS.length];
    const name = `${kind.names[Math.floor(i / KINDS.length) % kind.names.length]} ${i + 1}`;
    const price = chance.from(kind.low, kind.high);
    const cost = Math.round((price * chance.from(68, 91)) / 100) * 100;
    const factor = kind.sack && i % 3 === 0 ? kind.sack : 0;
    return {
      code: `G-${String(i + 1).padStart(3, '0')}`, name, category: kind.category, unit: kind.unit, isKilo: kind.unit === 'kilo', price, cost, vat: kind.isExempt ? 'Exempt' : 'Vatable', isBasic: Boolean(kind.isBasic), isMedicine: Boolean(kind.isMedicine), tracked: true,
      units: factor ? [{ name: `box of ${factor}`, factor, price: Math.round((price * factor * chance.from(93, 99)) / 100) }] : [], supplier: i % 5,
    };
  });
  for (const [name, unit, price, cost] of SERVICES) items.push({ code: `S-${items.length}`, name, category: 'Services', unit, price, cost, vat: 'Vatable', tracked: false, units: [] });
  const packs = items.filter((item) => item.category === 'Drinks').slice(0, 3).map((piece, i) => {
    const factor = [24, 6, 7][i];
    const pack = { ...piece, code: `P-${i + 1}`, name: `Case of ${factor}, ${piece.name}`, unit: 'case', price: Math.round(piece.price * factor * 0.95), cost: piece.cost * factor, units: [], isPack: true };
    items.push(pack);
    return { pack: pack.code, piece: piece.code, factor };
  });
  return { items, packs };
}

export const SUPPLIERS = [
  { name: 'North Grains', chargesVat: false, terms: 7 }, { name: 'City Grocers', chargesVat: true, terms: 30 }, { name: 'River Farm', chargesVat: false, terms: 0 },
  { name: 'Harbor Drinks', chargesVat: true, terms: 15 }, { name: 'Hill Hardware', chargesVat: true, terms: 45 },
];

/** limit in centavos, or null for somebody without one; days to pay, or null for what the shop gives everybody. */
export const makeCustomers = (chance, count) => Array.from({ length: count }, (_, i) => ({
  last: `Customer ${i + 1}`, company: i % 3 === 0 ? `Eatery ${i + 1}` : '', limit: i % 7 === 5 ? null : chance.from(10, 120) * 25000, days: i % 4 === 1 ? chance.one([0, 7, 30, 45]) : null,
}));

export const ID_CARDS = Array.from({ length: 14 }, (_, i) => ({ kind: i % 3 === 2 ? 'PWD' : 'Senior', id: `${i % 3 === 2 ? 'PWD' : 'OSCA'}-${1000 + i}`, name: `Holder ${i + 1}` }));
