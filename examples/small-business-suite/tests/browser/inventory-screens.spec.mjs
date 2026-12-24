// Every stock screen opens on the demo shop, fits its width, and reports no fault.
import { check } from './inventory-browser.mjs';

const SCREENS = {
  'inventory-stock': 'Banana ketchup 320 g', 'inventory-reorder': 'The orders', 'inventory-orders': 'Nothing is on order', 'inventory-order': 'Items', 'inventory-receive': 'Receive without an order', 'inventory-receipts': 'Sent back', 'inventory-transfer': 'Moved before', 'inventory-packs': 'Opened and packed before', 'inventory-count': 'Go to an item',
  'inventory-adjust': 'What happened?', 'inventory-adjustments': 'By paper', 'inventory-suppliers': 'Bohol Grocers Supply', 'reports-stock-value': 'By category', 'reports-stock-movement': 'Did not move', 'reports-purchases': 'By supplier', 'reports-payables': 'By bill', 'setup-locations': 'For the whole business',
};

await check('screens', 'every stock screen opens', async ({ go, keep, sees }) => {
  for (const [route, words] of Object.entries(SCREENS)) {
    await go(`#${route}`);
    await sees(words);
    await keep(route);
  }
});
