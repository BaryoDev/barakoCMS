// A small made-up hotel for the browser checks, so that they do not depend on what the practice businesses hold.
import { today } from '../shell/dates.mjs';

const ROOMS = [['101', 'Standard'], ['102', 'Standard'], ['201', 'Deluxe'], ['202', 'Deluxe'], ['Hall', 'Function hall']];
const RATES = { Standard: [1120, 1320], Deluxe: [2240, 2500], 'Function hall': [8000, null] };
const METHODS = [['Cash', 'Cash'], ['Card', 'Card', true], ['E-wallet', 'EWallet', true], ['Cheque', 'Cheque', true]];

export const businesses = [{
  id: 'check', name: 'Sample Seaside Inn', place: 'Sample Town',
  async seed(store, { users, newId }) {
    const steps = [];
    const add = (contentType, data) => { const id = newId(); steps.push({ op: 'create', contentType, id, data }); return id; };
    add('business', { Name: 'Sample Seaside Inn', Address: '1 Shore Road, Sample Town', Kind: 'Hotel', CheckInTime: '14:00', CheckOutTime: '12:00', LateRate: 0.5 });
    add('taxSetting', { EffectiveFrom: '2020-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' });
    const types = Object.fromEntries(Object.entries(RATES).map(([name, [plain, breakfast]], i) => {
      const id = add('roomType', { Name: name, Use: name.startsWith('Function') ? 'Function' : 'Guest', Capacity: 2, Sort: i });
      add('roomRate', { RoomType: id, Name: 'Standard', RoomOnly: plain, ...(breakfast && { WithBreakfast: breakfast, ExtraBed: 400, ExtraBreakfast: 200 }), DefaultFor: id });
      return [name, id];
    }));
    ROOMS.forEach(([code, type], i) => add('room', { Code: code, RoomType: types[type], Floor: code[0], Sort: i }));
    METHODS.forEach(([name, kind, reference], i) => add('payMethod', { Name: name, Kind: kind, Sort: i, NeedsReference: Boolean(reference) }));
    for (const user of users) add('staff', { Name: user.name, Position: user.role, UserId: user.id });
    add('item', { Code: 'TOWEL', Name: 'Extra towel', Kind: 'Goods', Unit: 'piece', Price: 50, DiscountEligible: false });
    await store.batch(steps, { key: `sample-${today()}` });
  },
}];
