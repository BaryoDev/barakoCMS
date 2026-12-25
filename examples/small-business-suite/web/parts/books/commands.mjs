// The commands of the books. Each is (store, input, ctx) => { steps, key, result }; web/engine/run.mjs submits the steps.
import * as cash from './commands/cash.mjs';
import { onDrawer } from '../shared/turns.mjs';

export const [payVoucher, voidVoucher, depositToBank, voidDeposit] = [cash.payVoucher, cash.voidVoucher, cash.depositToBank, cash.voidDeposit].map(onDrawer);
export { addAccount, addFund, setUpChart } from './commands/lists.mjs';
export { openingBalances, postEntry, reverseEntry } from './commands/entries.mjs';
export { isFinal, isInDrawer, voucherRoom } from './commands/cash.mjs';
export { closeMonth, closeYear, emptyMonths, reopenMonth, yearToClose } from './commands/periods.mjs';
