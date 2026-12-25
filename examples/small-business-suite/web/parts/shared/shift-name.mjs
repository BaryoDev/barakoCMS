export const SHIFT_NAMES = { hotel: 'Desk shift', pos: 'Till shift' };

/** What the shift screen of a part is called: only a business with a front desk and a till has two of them to tell apart. */
export function shiftName(ctx, part, alone = 'Shift') {
  const parts = ctx.tenant?.parts;
  return !parts || Object.keys(SHIFT_NAMES).every((id) => parts.includes(id)) ? SHIFT_NAMES[part] : alone;
}
