import { registerPart } from '../../shell/registry.mjs';
import { SHIFT_NAMES } from '../shared/shift-name.mjs';
import { MANAGERS, READERS, SELLERS } from './screens/common.mjs';
import { Sell } from './screens/sell.mjs';
import { Sales } from './screens/sales.mjs';
import { Sale } from './screens/sale.mjs';
import { Account, Accounts } from './screens/accounts.mjs';
import { Layaway, Layaways } from './screens/layaways.mjs';
import { Shift } from './screens/shift.mjs';
import { TillDay, TillSales } from './screens/reports.mjs';
import { TillShifts } from './screens/shift-list.mjs';

registerPart({
  id: 'pos', title: 'Till', icon: 'till',
  screens: [
    { id: 'sell', title: 'Sell', roles: SELLERS, component: Sell, order: 10 },
    { id: 'sales', title: 'Sales', roles: READERS, component: Sales, order: 20 },
    { id: 'layaways', title: 'Layaways', roles: SELLERS, component: Layaways, order: 25 },
    { id: 'accounts', title: 'Customer accounts', roles: READERS, component: Accounts, order: 30 },
    { id: 'shift', title: 'Shift', beside: { hotel: SHIFT_NAMES.pos }, roles: READERS, component: Shift, order: 40 },
    { id: 'sale', title: 'Sale', roles: READERS, component: Sale, order: 90, hidden: true },
    { id: 'layaway', title: 'Layaway', roles: SELLERS, component: Layaway, order: 92, hidden: true },
    { id: 'account', title: 'Customer account', roles: READERS, component: Account, order: 91, hidden: true },
  ],
});

registerPart({
  id: 'reports', for: 'pos',
  screens: [
    { id: 'till-day', title: 'Till day', roles: [...MANAGERS, 'Cashier'], component: TillDay, order: 30 },
    { id: 'till-shifts', title: 'Shifts', notBeside: 'hotel', roles: MANAGERS, component: TillShifts, order: 31 },
    { id: 'till-sales', title: 'Till sales', roles: MANAGERS, component: TillSales, order: 32 },
  ],
});
