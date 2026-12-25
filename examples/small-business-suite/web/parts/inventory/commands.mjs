// Everything the stock screens can do. Each is async (store, input, ctx) => { steps, key, result }.
import * as moves from './commands/moves.mjs';
import * as packs from './commands/packs.mjs';
import * as purchases from './commands/purchases.mjs';
import { onItsDay } from './commands/common.mjs';
import * as posting from './posting.mjs';
import { onDrawer } from '../shared/turns.mjs';

export const [addItem, adjustStock, enterOpeningStock, issueStock, postCount, recordCount, returnIssued, transferStock] = [
  moves.addItem, moves.adjustStock, moves.enterOpeningStock, moves.issueStock, moves.postCount, moves.recordCount, moves.returnIssued, moves.transferStock,
].map(onItsDay);
export const [makePack, openPack, createOrder, receiveDelivery, returnToSupplier] = [
  packs.makePack, packs.openPack, purchases.createOrder, purchases.receiveDelivery, purchases.returnToSupplier,
].map(onItsDay);
export const [paySupplier, voidSupplierPayment] = [onItsDay(purchases.paySupplier), purchases.voidSupplierPayment].map(onDrawer);
export { cancelCount } from './commands/moves.mjs';
export { addPack } from './commands/packs.mjs';
export { addSupplier, approveOrder, cancelOrder, closeOrder } from './commands/purchases.mjs';
export { declinePrice, setPrice, suggestPrice, workPrice } from './commands/prices.mjs';
export const postDay = onDrawer(posting.postDay);
