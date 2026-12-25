// Everything the till screens can do. Each is async (store, input, ctx) => { steps, key, result }; `quote` and `weekOf` only work things out.
import * as shifts from './commands/shift.mjs';
import * as selling from './commands/sell.mjs';
import * as after from './commands/after-sale.mjs';
import * as posting from './posting.mjs';
import { onDrawer } from '../shared/turns.mjs';

export const [closeShift, sell, startLayaway, addLayawayDeposit, releaseLayaway, cancelLayaway, collect, returnGoods, voidSale] = [
  shifts.closeShift, selling.sell, selling.startLayaway, selling.addLayawayDeposit, selling.releaseLayaway, after.cancelLayaway, after.collect, after.returnGoods, selling.voidSale,
].map(onDrawer);
export { openShift } from './commands/shift.mjs';
export { dropTicket, parkTicket } from './commands/sell.mjs';
export { approveCut } from './commands/agreed.mjs';
export { quote, weekOf } from './commands/pricing.mjs';
export const postDay = onDrawer(posting.postDay);
