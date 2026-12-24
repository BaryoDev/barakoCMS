import { html, Button, Select, Checkbox, QuantityInput, MoneyInput, Columns, Stack, Empty, Notice, Loading, money, daysBetween, useAction, useLoad, useState } from '../../../shell/kit.mjs';
import { calendar } from '../reports.mjs';
import { setRoomState } from '../commands.mjs';
import { ROOM_STATE, flat, inUse, plural } from './common.mjs';

const NOT_READY = ['Dirty', 'Cleaning', 'OutOfOrder'];
const overlaps = (span, from, to) => span.from < to && span.to > from;

/** Rooms with the state they are in and whether they are free for every one of these nights. */
export function useRooms(store, from, to) {
  return useLoad(async () => {
    if (!(from < to)) return null;
    const [rooms, types, rates, grid] = await Promise.all([
      store.list('room'), store.list('roomType'), store.list('roomRate'), calendar(store, { from, days: daysBetween(from, to) }),
    ]);
    const typeOf = new Map(types.map(flat).map((t) => [t.id, t]));
    const priceList = inUse(rates.map(flat));
    const stateOf = new Map(grid.rooms.map((r) => [r.id, r.state]));
    return inUse(rooms.map(flat)).map((room) => {
      const own = priceList.filter((r) => r.RoomType === room.RoomType).sort((a, b) => Boolean(b.DefaultFor) - Boolean(a.DefaultFor));
      const blocked = grid.blocks.some((b) => b.room === room.id && overlaps(b, from, to));
      const taken = grid.bars.some((b) => b.room === room.id && overlaps(b, from, to));
      return { ...room, type: typeOf.get(room.RoomType), rates: own, condition: stateOf.get(room.id), blocked, taken, free: !taken && !blocked };
    }).sort((a, b) => (a.type?.Sort ?? 99) - (b.type?.Sort ?? 99) || String(a.Code).localeCompare(String(b.Code), 'en', { numeric: true }));
  }, [store, from, to]);
}

export const pickOf = (room) => ({ room: room.id, rate: room.rates[0]?.id ?? '', breakfast: false, extraBeds: '0', extraBreakfasts: '0', ownPrice: false, price: '' });
export const toRoom = (p) => ({ room: p.room, rate: p.rate, breakfast: p.breakfast, extraBeds: Number(p.extraBeds) || 0, extraBreakfasts: Math.min(Number(p.extraBreakfasts) || 0, Number(p.extraBeds) || 0), ...(p.ownPrice && p.price ? { price: p.price } : {}) });

export const roomLabel = (r) => [r.Code, r.type?.Name, r.rates[0] && money(r.rates[0].RoomOnly), ROOM_STATE[r.condition]?.tone !== 'good' && ROOM_STATE[r.condition]?.label].filter(Boolean).join(', ');

const grid = { display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(148px, 1fr))', gap: 'var(--gap)' };
const card = { justifyContent: 'flex-start', textAlign: 'left', minHeight: '64px' };
const cardText = { display: 'flex', flexDirection: 'column', alignItems: 'flex-start', lineHeight: 1.35 };
const small = { fontWeight: 400, fontSize: '0.85em' };

function RoomCard({ room, on, toggle }) {
  const price = room.rates[0] ? money(room.rates[0].RoomOnly) : 'No price set';
  const ready = NOT_READY.includes(room.condition) ? ROOM_STATE[room.condition].label : '';
  return html`<${Button} name="rooms" icon=${on ? 'check' : undefined} aria-pressed=${on ? 'true' : 'false'} disabled=${!room.rates[0]} onClick=${toggle}
    style=${{ ...card, ...(on ? { background: 'var(--sea-tint)', borderColor: 'var(--sea)', boxShadow: 'inset 0 0 0 1px var(--sea)' } : {}) }}>
    <span style=${cardText}><span>${room.Code}</span><span style=${small}>${price}</span>${ready && html`<span style=${{ ...small, color: 'var(--wait)' }}>${ready}</span>`}</span>
  <//>`;
}

export function PickedRoom({ room, pick, onValue }) {
  const set = (patch) => onValue({ ...pick, ...patch });
  const rate = room.rates.find((r) => r.id === pick.rate) ?? room.rates[0];
  return html`<div style=${{ borderTop: '1px solid var(--line)', paddingTop: 'calc(var(--gap) * 2)' }}><${Stack}>
    <${Columns} min=${190}>
      <${Select} label=${`Price for room ${room.Code}`} value=${rate?.id ?? ''} onValue=${(next) => set({ rate: next })} options=${room.rates.map((r) => ({ value: r.id, label: `${r.Name}, ${money(r.RoomOnly)}` }))} />
      ${rate?.ExtraBed !== undefined && html`<${QuantityInput} label="Extra beds" places=${0} min="0" max="5" buttons value=${pick.extraBeds} onValue=${(extraBeds) => set({ extraBeds })} />`}
      ${Number(pick.extraBeds) > 0 && rate?.ExtraBreakfast !== undefined && html`<${QuantityInput} label="Extra breakfasts" places=${0} min="0" max=${pick.extraBeds} buttons hint="For the people in the extra beds." value=${pick.extraBreakfasts} onValue=${(extraBreakfasts) => set({ extraBreakfasts })} />`}
      ${pick.ownPrice && html`<${MoneyInput} label="Price a night" min="0" required value=${pick.price} onValue=${(price) => set({ price })} />`}
    <//>
    <${Columns} min=${190}>
      ${rate?.WithBreakfast !== undefined && html`<${Checkbox} label=${`With breakfast, ${money(rate.WithBreakfast)}`} value=${pick.breakfast} onValue=${(breakfast) => set({ breakfast })} />`}
      <${Checkbox} label="Use a different price" value=${pick.ownPrice} onValue=${(ownPrice) => set({ ownPrice, price: pick.price || (rate ? String(rate.RoomOnly) : '') })} />
    <//>
  <//></div>`;
}

/** A guest cannot walk into a room that is not cleaned, so the desk is told here and not only after saving. */
function NotReady({ rooms, run }) {
  const act = useAction();
  return rooms.map((room) => html`<${Notice} key=${room.id} tone="wait" title=${`Room ${room.Code}: ${ROOM_STATE[room.condition].label.toLowerCase()}`}
    action=${html`<${Button} busy=${act.busy} onClick=${() => act.go(() => run(setRoomState, { room: room.id, state: 'Clean' }, { saved: `Room ${room.Code} is marked clean` }))}>It is clean now<//>`}>
    The guest cannot check in before the room is ready. Ask housekeeping, or choose another room.<//>`);
}

export function RoomPicker({ rooms, picks, onValue, error, entering, run }) {
  const [showAll, setShowAll] = useState(false);
  if (!rooms.value && !rooms.loading && !rooms.error) return html`<p class="hint">Choose the dates first.</p>`;
  const toggle = (room) => onValue(picks.some((p) => p.room === room.id) ? picks.filter((p) => p.room !== room.id) : [...picks, pickOf(room)]);
  return html`<${Loading} of=${rooms}>${() => {
    const free = rooms.value.filter((r) => r.free);
    const taken = rooms.value.filter((r) => !r.free);
    const lost = picks.map((p) => rooms.value.find((r) => r.id === p.room)).filter((r) => r && !r.free);
    const waiting = entering ? free.filter((r) => picks.some((p) => p.room === r.id) && NOT_READY.includes(r.condition)) : [];
    const groups = [...new Set(free.map((r) => r.type?.Name ?? 'Rooms'))];
    return html`<${Stack}>
      ${lost.length > 0 && html`<${Notice} tone="bad" live title=${`Room ${lost.map((r) => r.Code).join(', ')} is taken on these nights`}
        action=${html`<${Button} onClick=${() => onValue(picks.filter((p) => !lost.some((r) => r.id === p.room)))}>Take it off<//>`}>Choose another room or other dates.<//>`}
      ${free.length === 0 && html`<${Empty} title="No room is free on all of these nights" body="Try fewer nights or other dates." />`}
      ${groups.map((name) => html`<div key=${name} role="group" aria-label=${name}>
        <p style=${{ margin: '0 0 6px', fontWeight: 600 }}>${name}</p>
        <div style=${grid}>${free.filter((r) => (r.type?.Name ?? 'Rooms') === name).map((room) => html`<${RoomCard} key=${room.id} room=${room} on=${picks.some((p) => p.room === room.id)} toggle=${() => toggle(room)} />`)}</div>
      </div>`)}
      ${taken.length > 0 && html`<p class="hint">${showAll ? `Not free: ${taken.map((r) => `${r.Code}${r.blocked ? ' (closed)' : ''}`).join(', ')}. ` : `${plural(taken.length, 'room')} not free on these nights. `}
        <button type="button" class="chip" aria-expanded=${showAll ? 'true' : 'false'} onClick=${() => setShowAll(!showAll)}>${showAll ? 'Hide' : 'Show which'}</button></p>`}
      ${error && html`<p class="error">${error}</p>`}
      ${waiting.length > 0 && html`<${NotReady} rooms=${waiting} run=${run} />`}
      ${picks.map((pick) => { const room = rooms.value.find((r) => r.id === pick.room); return room && html`<${PickedRoom} key=${pick.room} room=${room} pick=${pick} onValue=${(next) => onValue(picks.map((p) => (p.room === pick.room ? next : p)))} />`; })}
    <//>`;
  }}<//>`;
}
