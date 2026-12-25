// The commands of the books. Each is (store, input, ctx) => { steps, key, result }; web/engine/run.mjs submits the steps.
import * as cash from './commands/cash.mjs';
import * as entries from './commands/entries.mjs';
import * as periods from './commands/periods.mjs';
import { onAllBooks, onDrawer } from '../shared/turns.mjs';

export const [payVoucher, voidVoucher, depositToBank, voidDeposit] = [cash.payVoucher, cash.voidVoucher, cash.depositToBank, cash.voidDeposit].map(onDrawer);
export { addAccount, addFund, setUpChart } from './commands/lists.mjs';
export const [postEntry, reverseEntry] = [entries.postEntry, entries.reverseEntry].map(onDrawer);
export const [openingBalances, closeMonth, closeYear, reopenMonth] = [entries.openingBalances, periods.closeMonth, periods.closeYear, periods.reopenMonth].map(onAllBooks);
export { isFinal, isInDrawer, voucherRoom } from './commands/cash.mjs';
export { emptyMonths, monthsOf, yearToClose } from './commands/periods.mjs';
