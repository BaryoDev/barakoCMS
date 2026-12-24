import { registerPart } from '../../shell/registry.mjs';
import { DESK, EVERYONE, REPORT_READERS } from './screens/common.mjs';
import { Desk } from './screens/desk.mjs';
import { Calendar } from './screens/calendar.mjs';
import { BookingForm } from './screens/booking-form.mjs';
import { Bill } from './screens/bill.mjs';
import { Housekeeping } from './screens/housekeeping.mjs';
import { Shift } from './screens/shift.mjs';
import { DayReport } from './screens/day.mjs';
import { SetupRooms } from './screens/setup-rooms.mjs';
import { SetupAgents, SetupPackages, SetupRates } from './screens/setup-prices.mjs';
import { SetupBusiness, SetupPayMethods, SetupStaff, SetupTax } from './screens/setup-shared.mjs';
import { SetupItems } from './screens/setup-items.mjs';

registerPart({
  id: 'hotel', title: 'Hotel', icon: 'hotel',
  screens: [
    { id: 'desk', title: 'Front desk', roles: DESK, component: Desk, order: 10 },
    { id: 'calendar', title: 'Room calendar', roles: DESK, component: Calendar, order: 20 },
    { id: 'new', title: 'New booking', roles: DESK, component: BookingForm, order: 30 },
    { id: 'housekeeping', title: 'Housekeeping', roles: EVERYONE, component: Housekeeping, order: 40 },
    { id: 'shift', title: 'Shift', roles: [...DESK, 'Bookkeeper'], component: Shift, order: 50 },
    { id: 'bill', title: 'Bill', roles: [...DESK, 'Bookkeeper'], component: Bill, order: 90, hidden: true },
  ],
});

registerPart({
  id: 'reports',
  screens: [
    { id: 'hotel-day', title: 'Hotel day', roles: [...REPORT_READERS, 'Front desk'], component: DayReport, order: 10 },
  ],
});

const setUp = (id, title, component, order, roles = ['Supervisor']) => ({ id, title, component, order, roles });

registerPart({
  id: 'setup',
  screens: [
    setUp('business', 'Business', SetupBusiness, 10, ['Owner']),
    setUp('tax', 'Tax and discounts', SetupTax, 12, ['Supervisor', 'Bookkeeper']),
    setUp('staff', 'Staff', SetupStaff, 14),
    setUp('rooms', 'Rooms', SetupRooms, 20),
    setUp('rates', 'Room prices', SetupRates, 22),
    setUp('packages', 'Packages', SetupPackages, 24),
    setUp('agents', 'Agents', SetupAgents, 26),
    setUp('items', 'Items', SetupItems, 30),
    setUp('pay-methods', 'Ways to pay', SetupPayMethods, 40),
  ],
});
