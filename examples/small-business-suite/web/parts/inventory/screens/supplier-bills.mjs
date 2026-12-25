// A bill in a list: a delivery by its number, or what a project bought on account, which has none.
import { NO_NUMBER, numberColumn } from './common.mjs';

export const billName = (bill) => bill.what || bill.number || NO_NUMBER;
export const billColumn = { ...numberColumn('Bill', 'number'), value: billName, wrap: true };

/** Opens what the bill came from. */
export const openBill = (navigate) => (bill) => {
  if (bill.isCost) navigate('construction-project', { id: bill.project, tab: 'costs' });
  else if (bill.isByHand) navigate('books-journal');
  else navigate('inventory-receipt', { id: bill.id });
};
