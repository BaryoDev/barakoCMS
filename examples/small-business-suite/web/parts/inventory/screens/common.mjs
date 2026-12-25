import { html, useEffect, useState, Button, Notice, Screen, SearchPicker, Select, StatusTag, dec, qty, showDate, toasts } from '../../../shell/kit.mjs';
import { isBlank, listAll } from '../commands/common.mjs';
import { plural } from '../../hotel/screens/common.mjs';

export { above, below, flat, isManager, METHOD_KINDS, NO_NUMBER, named, numberColumn, plural } from '../../hotel/screens/common.mjs';

/** Inside a sentence and at its start, for an entry that may still wait for its number. */
export const theOne = (what, number) => (number ? `${what} ${number}` : `the new ${what}`);
export const TheOne = (what, number) => (number ? `${what} ${number}` : `The new ${what.toLowerCase()}`);

export const KEEPERS = ['Stock clerk', 'Supervisor'];
export const READERS = [...KEEPERS, 'Bookkeeper'];
export const PAYERS = ['Supervisor', 'Bookkeeper'];

export const REASONS = [
  { value: 'Damaged', label: 'Damaged', way: 'out' }, { value: 'Expired', label: 'Expired', way: 'out' }, { value: 'Lost', label: 'Lost', way: 'out' }, { value: 'OwnUse', label: 'Own use', way: 'out' },
  { value: 'Found', label: 'Found', way: 'in' }, { value: 'Correction', label: 'Wrong number', way: 'set' }, { value: 'Other', label: 'Other', way: 'set' },
];
export const reasonText = (value) => REASONS.find((r) => r.value === value)?.label ?? value ?? '';
export const MOVES = {
  Opening: 'Opening stock', Adjust: 'Adjustment', Count: 'Count', TransferOut: 'Moved out', TransferIn: 'Moved in', Issue: 'Taken for use', IssueBack: 'Put back', SaleVoid: 'Voided sale',
  Sale: 'Sold', SaleReturn: 'Returned by a customer', Receipt: 'Delivered', SupplierReturn: 'Back to the supplier', ConvertOut: 'Taken to open or fill a pack', ConvertIn: 'Came from a pack or its pieces',
};
const ORDER_STATUS = {
  Draft: ['wait', 'Waits for approval'], Approved: ['info', 'Approved'], Part: ['wait', 'Partly received'], Received: ['good', 'Received'], Closed: ['neutral', 'Closed'], Cancelled: ['neutral', 'Cancelled'],
};

const isZero = (x) => isBlank(x) || dec(x).isZero();
export function orderStatus(order) {
  const came = order.lines.some((line) => !isZero(line.received));
  if (order.state === 'Approved') return came ? 'Part' : 'Approved';
  if (order.state === 'Closed') return order.lines.every((line) => isZero(line.left)) ? 'Received' : 'Closed';
  return order.state;
}
export const orderWords = (order) => ORDER_STATUS[orderStatus(order)]?.[1] ?? order.state;
export const OrderTag = ({ order }) => html`<${StatusTag} tone=${ORDER_STATUS[orderStatus(order)]?.[0]}>${orderWords(order)}<//>`;

export const COUNT_STATE = { Open: ['wait', 'Waits for posting'], Posted: ['good', 'Posted'], Cancelled: ['neutral', 'Cancelled'] };
export const CountTag = ({ state }) => html`<${StatusTag} tone=${COUNT_STATE[state]?.[0]}>${COUNT_STATE[state]?.[1] ?? state}<//>`;

const byName = (a, b) => String(a.Name).localeCompare(String(b.Name), 'en', { numeric: true, sensitivity: 'base' });

/** The lists every stock form chooses from. `home` is the place the shop sells from. */
export async function readLists(store) {
  const [items, units, places, suppliers, staff, [settings]] = await Promise.all(['item', 'itemUnit', 'location', 'supplier', 'staff', 'stockSetting'].map((type) => listAll(store, type)));
  const open = places.filter((p) => !p.Inactive).sort(byName);
  return {
    items: items.sort(byName), units: units.filter((u) => !u.Inactive), places: open, suppliers: suppliers.sort(byName), staff: staff.sort(byName), settings,
    home: open.find((p) => p.id === settings?.Location)?.id ?? open[0]?.id ?? '',
  };
}
export const nameIn = (rows, id) => rows.find((r) => r.id === id)?.Name ?? '';
export const inUse = (rows) => rows.filter((r) => !r.Inactive);
export const asOptions = (rows) => rows.map((r) => ({ value: r.id, label: r.Name }));

/** "2 x box of 24, 3 pack" for an amount that fills at least one larger unit. */
export function inLarger(amount, item, units) {
  if (isBlank(amount)) return '';
  const fits = units.filter((u) => u.Item === item.id && dec(u.Factor).cmp(1) > 0 && dec(amount).cmp(u.Factor) >= 0).sort((a, b) => b.Factor - a.Factor)[0];
  if (!fits) return '';
  const whole = dec(amount).div(fits.Factor).toString().split('.')[0];
  const rest = dec(amount).sub(dec(whole).mul(fits.Factor));
  return `${whole} x ${fits.Name}${rest.isZero() ? '' : `, ${qty(rest)} ${item.Unit}`}`;
}
export const unitOptions = (item, units) => [item.Unit, ...units.filter((u) => u.Item === item.id).map((u) => u.Name)].map((name) => ({ value: name, label: name }));
export const factorOf = (item, units, name) => (name === item.Unit ? 1 : units.find((u) => u.Item === item.id && u.Name === name)?.Factor ?? 1);
export const holds = (item, units, name) => (isBlank(name) || name === item.Unit ? '' : `1 ${name} contains ${qty(factorOf(item, units, name))} ${item.Unit}`);

/** Finds an item by any part of its name, its code or a barcode, its own or that of a box. */
export function ItemPicker({ items, units, has, onPick, onNew, label = 'Add an item', ...more }) {
  const barcodes = (item) => [item.Barcode, ...units.filter((u) => u.Item === item.id).map((u) => u.Barcode)].filter(Boolean).join(' ');
  const options = items.map((item) => ({ id: item.id, title: item.Name, sub: [item.Code, item.Barcode].filter(Boolean).join(', '), code: item.Barcode ?? item.Code, search: `${item.Code} ${barcodes(item)}`, aside: has ? has(item) : item.Unit }));
  return html`<${SearchPicker} label=${label} placeholder="Scan, or type a name or code" options=${options} clearOnPick value="" onPick=${(o) => onPick(items.find((i) => i.id === o.id))} create=${onNew && { label: 'Add a new item', onCreate: onNew }} ...${more} />`;
}

export const PlaceSelect = ({ places, label = 'Place', all, ...field }) => html`<${Select} label=${label} required=${!all} options=${[...(all ? [{ value: '', label: 'All places' }] : []), ...asOptions(places)]} ...${field} />`;

const PHONE = '(max-width: 699px)';
export function useNarrow() {
  const [narrow, setNarrow] = useState(() => matchMedia(PHONE).matches);
  useEffect(() => {
    const query = matchMedia(PHONE);
    const tell = () => setNarrow(query.matches);
    query.addEventListener('change', tell);
    return () => query.removeEventListener('change', tell);
  }, []);
  return narrow;
}

/** A screen whose one main button is at the top at a desk, and at the thumb on a phone. */
export function Page({ main, more, ...screen }) {
  const narrow = useNarrow();
  return html`<${Screen} ...${screen} main=${narrow ? main : null} more=${narrow ? more : (main || more) && html`${main}${more}`} />`;
}

/** Runs a command whose entry gets a number, and says the number. Without internet there is none yet, and the shell says so. */
export async function runNumbered({ run, store }, command, input, words) {
  const message = (r, number) => {
    const { title, detail, ...more } = words(number, r);
    return { title, detail: [detail, ...(r.result.warnings ?? [])].filter(Boolean).join(' '), ...more };
  };
  const done = await run(command, input, { saved: (r) => (r.queued ? message(r, '') : null) });
  if (!done.queued) toasts.good(message(done, (await store.get(done.result.id))?.data.Number ?? ''));
  return done;
}

export const NoPlaces = ({ navigate }) => html`<${Notice} tone="wait" title="No place is set up yet" action=${html`<${Button} onClick=${() => navigate('setup-locations')}>Set up places<//>`}>Stock is kept in a place, such as the shop or a stock room. The owner adds the first one in Setup.<//>`;

export const dueWords = (day, today) => (!day ? '' : day < today ? `Due ${showDate(day, 'short')}, late` : `Due ${showDate(day, 'short')}`);
export const linesText = (count) => plural(count, 'item');
