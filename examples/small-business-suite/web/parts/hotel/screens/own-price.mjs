import { dec, checkMoney } from '../../../shell/kit.mjs';

const listed = (pick, room) => { const rate = room.rates.find((r) => r.id === pick.rate) ?? room.rates[0]; return dec((pick.breakfast ? rate?.WithBreakfast : rate?.RoomOnly) ?? 0); };

/** A price typed below the list needs a reason and an approval. */
export const belowList = (pick, room) => Boolean(pick && room && pick.ownPrice && pick.price && !checkMoney(pick.price) && dec(pick.price).cmp(listed(pick, room)) < 0);
