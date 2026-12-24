// For one calculation and one set of facts: what the earlier method gives, what the suite gives, and why they differ.
import { HOTEL, HOTEL_REASONS } from './explain/hotel.mjs';
import { SHOP, SHOP_REASONS } from './explain/shop.mjs';

const calculations = { ...HOTEL, ...SHOP };

export const REASONS = { ...HOTEL_REASONS, ...SHOP_REASONS };

export async function explain(calc, input) {
  const work = calculations[calc];
  if (!work) throw new Error(`No explanation is written for ${calc}.`);
  return work(input);
}
