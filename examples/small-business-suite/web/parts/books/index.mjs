import { registerPart } from '../../shell/registry.mjs';
import { KEEPERS, PAYERS } from './screens/common.mjs';
import { AccountsScreen } from './screens/accounts.mjs';
import { DepositsScreen } from './screens/deposits.mjs';
import { EntryScreen, OpeningScreen } from './screens/entry.mjs';
import { JournalScreen } from './screens/journal.mjs';
import { CashBookReport, JournalReport, LedgerReport, TrialBalanceReport, VatReport } from './screens/ledgers.mjs';
import { MonthsScreen } from './screens/months.mjs';
import { PostScreen } from './screens/post.mjs';
import { ReceivableScreen, ReceivablesScreen } from './screens/receivables.mjs';
import { BalanceSheetReport, FundsReport, IncomeReport } from './screens/statements.mjs';
import { VoucherForm, VouchersScreen } from './screens/vouchers.mjs';

registerPart({
  id: 'books',
  screens: [
    { id: 'post', title: 'Post the day', roles: KEEPERS, component: PostScreen, order: 10 },
    { id: 'vouchers', title: 'Money paid out', roles: PAYERS, component: VouchersScreen, order: 20 },
    { id: 'deposits', title: 'Bank deposits', roles: KEEPERS, component: DepositsScreen, order: 30 },
    { id: 'receivables', title: 'Customer accounts', roles: PAYERS, component: ReceivablesScreen, order: 35 },
    { id: 'journal', title: 'Journal', roles: KEEPERS, component: JournalScreen, order: 40 },
    { id: 'months', title: 'Close a month', roles: KEEPERS, component: MonthsScreen, order: 50 },
    { id: 'accounts', title: 'Accounts', roles: KEEPERS, component: AccountsScreen, order: 60 },
    { id: 'voucher', title: 'Pay money out', roles: PAYERS, component: VoucherForm, order: 90, hidden: true },
    { id: 'entry', title: 'Write a journal entry', roles: KEEPERS, component: EntryScreen, order: 91, hidden: true },
    { id: 'receivable', title: 'Customer account', roles: PAYERS, component: ReceivableScreen, order: 93, hidden: true },
    { id: 'opening', title: 'Opening balances', roles: KEEPERS, component: OpeningScreen, order: 92, hidden: true },
  ],
});

registerPart({
  id: 'reports',
  for: 'books',
  screens: [
    { id: 'trial-balance', title: 'Trial balance', roles: KEEPERS, component: TrialBalanceReport, order: 70 },
    { id: 'ledger', title: 'Ledger', roles: KEEPERS, component: LedgerReport, order: 71 },
    { id: 'income', title: 'Income statement', roles: KEEPERS, component: IncomeReport, order: 72 },
    { id: 'balance-sheet', title: 'Balance sheet', roles: KEEPERS, component: BalanceSheetReport, order: 73 },
    { id: 'cash-book', title: 'Cash book', roles: KEEPERS, component: CashBookReport, order: 74 },
    { id: 'journal', title: 'Journal, line by line', roles: KEEPERS, component: JournalReport, order: 75 },
    { id: 'vat', title: 'VAT summary', roles: KEEPERS, component: VatReport, order: 76 },
    { id: 'funds', title: 'Fund activities', roles: KEEPERS, component: FundsReport, order: 77 },
  ],
});
