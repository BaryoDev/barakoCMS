import { registerPart } from '../../shell/registry.mjs';
import { KEEPERS, PAYERS, READERS } from './screens/common.mjs';
import { Stock } from './screens/stock.mjs';
import { Item } from './screens/item.mjs';
import { Reorder } from './screens/reorder.mjs';
import { Orders } from './screens/orders.mjs';
import { Order } from './screens/order.mjs';
import { Receive } from './screens/receive.mjs';
import { Receipts } from './screens/receipts.mjs';
import { Receipt } from './screens/receipt.mjs';
import { Expiry } from './screens/expiry.mjs';
import { Transfer } from './screens/transfer.mjs';
import { Packs } from './screens/packs.mjs';
import { Count } from './screens/count.mjs';
import { Adjust } from './screens/adjust.mjs';
import { Adjustments } from './screens/adjustments.mjs';
import { Supplier, Suppliers } from './screens/suppliers.mjs';
import { Payables, Purchases, StockMovement, StockValue } from './screens/report-stock.mjs';
import { SetupPlaces } from './screens/setup-places.mjs';

registerPart({
  id: 'inventory', title: 'Stock', icon: 'stock',
  screens: [
    { id: 'stock', title: 'Stock on hand', roles: READERS, component: Stock, order: 10 },
    { id: 'reorder', title: 'What to buy', roles: KEEPERS, component: Reorder, order: 20 },
    { id: 'orders', title: 'Purchase orders', roles: READERS, component: Orders, order: 30 },
    { id: 'receive', title: 'Receive a delivery', roles: KEEPERS, component: Receive, order: 40 },
    { id: 'receipts', title: 'Deliveries', roles: READERS, component: Receipts, order: 50 },
    { id: 'expiry', title: 'Expiry dates', roles: READERS, component: Expiry, order: 55 },
    { id: 'transfer', title: 'Move stock', roles: KEEPERS, component: Transfer, order: 60 },
    { id: 'packs', title: 'Open a pack', roles: KEEPERS, component: Packs, order: 65 },
    { id: 'count', title: 'Count stock', roles: KEEPERS, component: Count, order: 70 },
    { id: 'adjust', title: 'Correct the stock', roles: KEEPERS, component: Adjust, order: 80 },
    { id: 'adjustments', title: 'Past counts and corrections', roles: READERS, component: Adjustments, order: 85 },
    { id: 'suppliers', title: 'Suppliers', roles: READERS, component: Suppliers, order: 90 },
    { id: 'item', title: 'Stock card', roles: READERS, component: Item, hidden: true },
    { id: 'order', title: 'Purchase order', roles: READERS, component: Order, hidden: true },
    { id: 'receipt', title: 'Delivery', roles: READERS, component: Receipt, hidden: true },
    { id: 'supplier', title: 'Supplier', roles: READERS, component: Supplier, hidden: true },
  ],
});

registerPart({
  id: 'reports', for: 'inventory',
  screens: [
    { id: 'stock-value', title: 'Value of the stock', roles: PAYERS, component: StockValue, order: 40 },
    { id: 'stock-movement', title: 'Movement of the stock', roles: READERS, component: StockMovement, order: 42 },
    { id: 'purchases', title: 'Purchases', roles: PAYERS, component: Purchases, order: 44 },
    { id: 'payables', title: 'Owed to suppliers', roles: PAYERS, component: Payables, order: 46 },
  ],
});

registerPart({ id: 'setup', for: 'inventory', screens: [{ id: 'locations', title: 'Places', roles: ['Owner'], component: SetupPlaces, order: 32 }] });
