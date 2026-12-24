import { html, Columns, TextInput, dec, checkMoney } from '../../../shell/kit.mjs';
import { Approver } from './approver.mjs';

const listed = (pick, room) => { const rate = room.rates.find((r) => r.id === pick.rate) ?? room.rates[0]; return dec((pick.breakfast ? rate?.WithBreakfast : rate?.RoomOnly) ?? 0); };

/** A price typed below the list needs a reason and somebody's approval. */
export const belowList = (pick, room) => Boolean(pick && room && pick.ownPrice && pick.price && !checkMoney(pick.price) && dec(pick.price).cmp(listed(pick, room)) < 0);

export const OwnPrice = ({ form, ctx, staff, show }) => show && html`<${Columns} min=${220}>
  <${TextInput} label="Why is the price lower?" required ...${form.field('reason')} /><${Approver} ctx=${ctx} staff=${staff} ...${form.field('approvedBy')} /><//>`;
