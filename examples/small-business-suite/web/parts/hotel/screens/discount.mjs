import { html, Choice, Select, TextInput, MoneyInput, QuantityInput, Columns, Stack, Checkbox, dec, checkQuantity, checkMoney } from '../../../shell/kit.mjs';
import { above } from './common.mjs';

const BY_LAW = ['Senior', 'PWD', 'Athlete'];
export const isByLaw = (kind) => BY_LAW.includes(kind);
export const noDiscount = { group: 'None', kind: 'None', people: '1', entitled: '1', cards: [], way: 'percent', percentOff: '', amountOff: '', approvedBy: '', promo: false };

const CARD = { Senior: 'Senior citizen ID number', PWD: 'PWD ID number', Athlete: 'Athlete ID number' };
const cardsOf = (v) => Array.from({ length: Math.min(20, Math.max(1, Number(v.entitled) || 1)) }, (_, i) => v.cards[i] ?? { id: '', name: '' });

/** The first thing missing, in words, or ''. */
export function checkDiscount(v) {
  if (v.kind === 'None') return '';
  if (!isByLaw(v.kind)) {
    if (!v.kind) return 'Choose the kind of discount.';
    return v.way === 'percent' ? checkQuantity(v.percentOff, { required: true, min: 0, max: 100, places: 2 }) : checkMoney(v.amountOff, { required: true, min: 0 });
  }
  const count = checkQuantity(v.people, { required: true, min: 1, places: 0 }) || checkQuantity(v.entitled, { required: true, min: 1, places: 0 });
  if (count) return count;
  if (dec(v.entitled).cmp(dec(v.people)) > 0) return 'More people have an ID than are sharing. Correct one of the two numbers.';
  const promo = v.promo && checkQuantity(v.percentOff, { required: true, min: 0, max: 100, places: 2 });
  if (promo) return promo;
  const missing = cardsOf(v).findIndex((c) => !c.id.trim());
  return missing < 0 ? '' : `Type the ID number of person ${missing + 1}. The discount is not allowed without it.`;
}

/** What the commands take. With `draft` a number not typed yet is filled in, so that the price can already be shown. */
export function toDiscount(v, { draft = false } = {}) {
  if (v.kind === 'None' || !v.kind) return null;
  if (!isByLaw(v.kind)) {
    const given = v.way === 'percent' ? { percentOff: v.percentOff || '0', amountOff: '' } : { percentOff: '', amountOff: v.amountOff || '0' };
    return { kind: v.kind, ...given, approvedBy: v.approvedBy || null };
  }
  const cards = cardsOf(v);
  const byLaw = {
    kind: v.kind, people: Number(v.people) || 1, entitled: Number(v.entitled) || 1,
    ids: cards.map((c) => c.id.trim() || (draft ? 'to follow' : '')), names: cards.map((c) => c.name.trim()),
  };
  return v.promo && above(readable(v.percentOff)) ? [byLaw, { kind: 'Promo', percentOff: v.percentOff }] : byLaw;
}
const readable = (text) => (checkQuantity(text) ? '0' : text || '0');

export function DiscountFields({ value, onValue, error, staff = [], label = 'Discount', each = 'charge' }) {
  const v = value;
  const set = (patch) => onValue({ ...v, ...patch });
  const chooseGroup = (group) => set({ group, kind: group === 'Other' ? 'Promo' : group });
  const cards = cardsOf(v);
  const setCard = (i, patch) => set({ cards: cards.map((c, n) => (n === i ? { ...c, ...patch } : c)) });
  const firstEmpty = cards.findIndex((c) => !c.id.trim());
  return html`<${Stack}>
    <${Choice} label=${label} value=${v.group} onValue=${chooseGroup} options=${[
      { value: 'None', label: 'No discount' }, { value: 'Senior', label: 'Senior' }, { value: 'PWD', label: 'PWD' }, { value: 'Other', label: 'Other' }]} />
    ${isByLaw(v.kind) && html`
      <${Columns} min=${200}>
        <${QuantityInput} label="Guests sharing the room" places=${0} min="1" max="50" buttons required value=${v.people} onValue=${(people) => set({ people })} />
        <${QuantityInput} label=${v.kind === 'Senior' ? 'How many are seniors' : v.kind === 'PWD' ? 'How many are PWD' : 'How many are entitled'} places=${0} min="1" max="20" buttons required
          value=${v.entitled} onValue=${(entitled) => set({ entitled })} />
      <//>
      ${cards.map((card, i) => html`<${Columns} key=${i} min=${200}>
        <${TextInput} label=${`${CARD[v.kind]}${cards.length > 1 ? `, person ${i + 1}` : ''}`} name="discount" required value=${card.id} onValue=${(id) => setCard(i, { id })}
          error=${error && i === (firstEmpty < 0 ? 0 : firstEmpty) ? error : ''} />
        <${TextInput} label="Name on the ID" value=${card.name} onValue=${(name) => setCard(i, { name })} />
      <//>`)}
      <${Checkbox} label="The guest also has a promo" hint="The two are not added together. The guest gets the lower price." value=${v.promo} onValue=${(promo) => set({ promo })} />
      ${v.promo && html`<${QuantityInput} label="Promo, percent off" unit="%" places=${2} min="0" max="100" required value=${v.percentOff} onValue=${(percentOff) => set({ percentOff })} />`}`}
    ${v.group === 'Other' && html`
      <${Columns} min=${200}>
        <${Select} label="Kind of discount" value=${v.kind} onValue=${(kind) => set({ kind })} options=${[
          { value: 'Promo', label: 'Promo' }, { value: 'Manual', label: 'Agreed with the guest' }, { value: 'Athlete', label: 'National athlete' }]} />
        ${!isByLaw(v.kind) && html`<${Choice} label="Taken off as" value=${v.way} onValue=${(way) => set({ way })} options=${[{ value: 'percent', label: 'Percent' }, { value: 'amount', label: 'Amount' }]} />`}
        ${!isByLaw(v.kind) && (v.way === 'percent'
          ? html`<${QuantityInput} label="Percent off" name="discount" unit="%" places=${2} min="0" max="100" required value=${v.percentOff} onValue=${(percentOff) => set({ percentOff })} error=${error} />`
          : html`<${MoneyInput} label=${`Amount off each ${each}`} name="discount" min="0" required value=${v.amountOff} onValue=${(amountOff) => set({ amountOff })} error=${error} />`)}
        ${v.kind === 'Manual' && html`<${Select} label="Approved by" value=${v.approvedBy} onValue=${(approvedBy) => set({ approvedBy })} options=${staff.map((s) => ({ value: s.id, label: s.Name }))} />`}
      <//>`}
  <//>`;
}
