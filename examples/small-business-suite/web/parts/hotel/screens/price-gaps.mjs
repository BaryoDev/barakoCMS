import { html, Notice, Stack } from '../../../shell/kit.mjs';

const inUse = (rates, type) => rates.filter((r) => r.RoomType === type.id && !r.Inactive);
const named = (types) => types.map((t) => t.Name).join(', ');

/** Types of room that have no price at all, or several with none of them used first. */
export function PriceGaps({ types, rates }) {
  const without = types.filter((t) => inUse(rates, t).length === 0);
  const unmarked = types.filter((t) => inUse(rates, t).length > 0 && !inUse(rates, t).some((r) => r.DefaultFor));
  if (without.length + unmarked.length === 0) return null;
  return html`<${Stack}>
    ${without.length > 0 && html`<${Notice} tone="wait" title=${`No price yet: ${named(without)}`}>Rooms of this type cannot be booked before they have a price. Add it under Room prices.<//>`}
    ${unmarked.length > 0 && html`<${Notice} tone="wait" title=${`No price is used first: ${named(unmarked)}`}>Open one of its prices under Room prices and tick "Use this price first".<//>`}
  <//>`;
}
