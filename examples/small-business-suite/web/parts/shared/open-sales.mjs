// The few sales that are not finished: layaways and tickets on hold. All other sales of all years are not read to find them.
import { stillIn } from '../../engine/still-in.mjs';
import { flat } from '../hotel/commands/common.mjs';

/** What a sale has once it is no longer open. */
const ENDED = [{ CompletedAt: { gte: '1990-01-01' } }, { EndReason: { ne: '' } }];
const open = async (store, where) => (await stillIn(store, 'sale', { where, state: 'Open', ended: ENDED })).map(flat);

/** The layaways that are still open, of any year. */
export const openLayaways = (store) => open(store, { Kind: 'Layaway' });

/** The tickets on hold. One gets its label when it is put on hold. */
export const heldTickets = (store) => open(store, { Kind: 'Sale', Label: { ne: '' } });
