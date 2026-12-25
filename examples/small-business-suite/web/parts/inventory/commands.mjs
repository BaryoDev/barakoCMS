// Everything the stock screens can do. Each is async (store, input, ctx) => { steps, key, result }.
import * as purchases from './commands/purchases.mjs';
import { onDrawer } from '../shared/turns.mjs';

export const [paySupplier, voidSupplierPayment] = [purchases.paySupplier, purchases.voidSupplierPayment].map(onDrawer);
export {
  addItem, adjustStock, cancelCount, enterOpeningStock, issueStock, postCount, recordCount, returnIssued, transferStock,
} from './commands/moves.mjs';
export {
  addSupplier, approveOrder, cancelOrder, closeOrder, createOrder, receiveDelivery, returnToSupplier,
} from './commands/purchases.mjs';
export { addPack, makePack, openPack } from './commands/packs.mjs';
export { declinePrice, setPrice, suggestPrice, workPrice } from './commands/prices.mjs';
export { postDay } from './posting.mjs';
