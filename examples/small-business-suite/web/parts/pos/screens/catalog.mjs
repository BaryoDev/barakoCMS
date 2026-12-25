// What the till sells, held in memory: a scan must be on the screen at once, also when the server is far or cannot be reached.
import { dec, money, qty, useCallback, useEffect, useRef, useState } from '../../../shell/kit.mjs';
import { whole } from '../../../engine/whole.mjs';
import { levelId } from '../../inventory/commands/common.mjs';
import { flat } from './common.mjs';

const KEPT = ['item', 'itemUnit', 'itemTerms', 'itemCategory', 'taxSetting', 'shopSetting', 'stockSetting', 'payMethod', 'location', 'business'];
const latest = new WeakMap();

/** The prices, units and rates come from memory and everything else from the store, so what is saved is what the customer was told. */
export const quick = (store) => latest.get(store) ?? store;

export const saysVat = (catalog, lines) => lines.some((line) => catalog.rates.find((rate) => rate.id === line.TaxSetting)?.VatRegistered);

function keptStore(store, entries) {
  const byId = new Map(Object.values(entries).flat().map((entry) => [entry.id, entry]));
  const fits = ({ where = {}, state }) => (entry) => (state === undefined || entry.state === state) && Object.entries(where).every(([field, value]) => entry.data[field] === value);
  return {
    list: async (type, query = {}) => (entries[type] ? entries[type].filter(fits(query)) : store.list(type, query)),
    get: async (id) => byId.get(id) ?? store.get(id),
    preview: (type, data) => store.preview(type, data), definition: (type) => store.definition(type), can: (...what) => store.can(...what),
    get status() { return store.status; },
  };
}

function sellable(item, unit) {
  const price = unit ? unit.Price : item.Price;
  const unitName = unit?.Name ?? item.Unit;
  return {
    id: `${item.id}|${unit?.id ?? ''}`, item: item.id, unit: unit?.id, name: item.Name, title: unit ? `${item.Name}, ${unit.Name}` : item.Name, unitName, itemCode: unit ? undefined : item.Code,
    barcode: unit ? unit.Barcode : item.Barcode, price, factor: unit?.Factor ?? 1, category: item.Category ?? '', search: [item.Code, item.Barcode, unit?.Barcode].filter(Boolean).join(' '),
    aside: price === undefined || price === null ? 'No price' : money(price),
  };
}

async function readCatalog(store) {
  const lists = await Promise.all(KEPT.map((type) => (store.definition(type) && store.can('read', type) ? whole(store, type) : [])));
  const entries = Object.fromEntries(KEPT.map((type, i) => [type, [...lists[i]]]));
  const rows = Object.fromEntries(KEPT.map((type) => [type, entries[type].map(flat)]));
  const units = rows.itemUnit.filter((unit) => !unit.Inactive);
  const items = rows.item.filter((item) => !item.Inactive).sort((a, b) => a.Name.localeCompare(b.Name));
  latest.set(store, keptStore(store, entries));
  const settings = rows.shopSetting[0] ?? {};
  return {
    options: items.flatMap((item) => [sellable(item), ...units.filter((unit) => unit.Item === item.id).map((unit) => sellable(item, unit))]),
    items: new Map(rows.item.map((item) => [item.id, item])), categories: rows.itemCategory.sort((a, b) => (a.Sort ?? 999) - (b.Sort ?? 999)), settings, rates: rows.taxSetting,
    methods: rows.payMethod.filter((m) => !m.Inactive).sort((a, b) => (a.Sort ?? 999) - (b.Sort ?? 999)), place: settings.Location ?? rows.stockSetting[0]?.Location ?? null,
  };
}

const isAbout = (types, wanted) => !types?.length || types.some((type) => wanted.has(type.toLowerCase()));
const OLD_AFTER_MS = 10 * 60 * 1000;
const WATCHED = new Set(KEPT.map((type) => type.toLowerCase()));

/** { catalog, levels, onHand(item), afterSale(items), error, reload }. Stock on hand is read once, then only for what was just sold. An item that never had stock has none; null means that nothing is known. */
export function useCatalog(store) {
  const [state, setState] = useState({ catalog: null, error: null });
  const [levels, setLevels] = useState(null);
  const alive = useRef(true);
  const readAt = useRef(0);
  const reload = useCallback(() => readCatalog(store).then((catalog) => { readAt.current = Date.now(); if (alive.current) setState({ catalog, error: null }); }, (error) => alive.current && setState((old) => ({ ...old, error }))), [store]);
  useEffect(() => {
    alive.current = true;
    reload();
    const off = store.on('change', ({ types } = {}) => { if (isAbout(types, WATCHED)) reload(); });
    return () => { alive.current = false; off?.(); };
  }, [reload]);
  const place = state.catalog?.place;
  useEffect(() => {
    if (!place || !store.definition('stockLevel') || !store.can('read', 'stockLevel')) return;
    whole(store, 'stockLevel', { where: { Location: place } }).then((rows) => alive.current && setLevels(new Map(rows.map(({ data }) => [data.Item, data.Balance]))), () => {});
  }, [store, place]);
  const seeLevels = async (items) => {
    const now = await Promise.all(items.map(async (item) => [item, (await store.get(levelId(item, place)).catch(() => null))?.data.Balance]));
    if (alive.current) setLevels((old) => old && new Map([...old, ...now.filter(([, balance]) => balance !== undefined)]));
  };
  /** Between two customers is the time to look for new prices: never while a sale is on the screen. */
  const afterSale = (items) => {
    seeLevels([...new Set(items)].filter((item) => state.catalog?.items.get(item)?.TrackStock));
    if (Date.now() - readAt.current > OLD_AFTER_MS) reload();
  };
  const onHand = (item) => (state.catalog?.items.get(item)?.TrackStock && levels ? levels.get(item) ?? 0 : null);
  return { ...state, levels, onHand, afterSale, reload };
}

/** "RIC-01, kilo, 92 on hand". A unit that holds several says how many whole ones there are. */
export function describe(option, onHand) {
  const held = onHand(option.item);
  const whole = held === null ? null : option.factor === 1 ? dec(held) : dec(held).div(dec(option.factor)).floor();
  return [option.itemCode, option.unitName, whole && `${qty(whole)} on hand`].filter(Boolean).join(', ');
}
