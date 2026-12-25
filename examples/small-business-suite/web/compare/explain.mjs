// For one calculation and one set of facts: what the earlier method gives, what the suite gives, and why they differ.
import { FACTS } from './explain/facts.mjs';
import { HOTEL, HOTEL_REASONS } from './explain/hotel.mjs';
import { REFUSED_REASONS, answerTo } from './explain/refused.mjs';
import { EARLIER, SHOP, SHOP_REASONS } from './explain/shop.mjs';

const calculations = { ...HOTEL, ...SHOP };

export const REASONS = { ...HOTEL_REASONS, ...SHOP_REASONS, ...REFUSED_REASONS };

const earlierOf = (calc) => HOTEL[calc]?.earlier ?? ((facts) => EARLIER[calc](facts, new Set()));

export async function explain(calc, input) {
  const work = calculations[calc];
  if (!work) throw new Error(`No explanation is written for ${calc}.`);
  return answerTo({ work, earlier: earlierOf(calc), shape: FACTS[calc] }, input);
}
