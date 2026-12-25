import { registerPart } from '../../shell/registry.mjs';
import { DESK, EVERYONE, REPORT_READERS } from './screens/common.mjs';
import { Desk } from './screens/desk.mjs';
import { Calendar } from './screens/calendar.mjs';
import { BookingForm } from './screens/booking-form.mjs';
import { Bill } from './screens/bill.mjs';
import { Housekeeping } from './screens/housekeeping.mjs';
import { Shift } from './screens/shift.mjs';
import { DayReport } from './screens/day.mjs';
import { AgentReport, RoomRevenue, SourceReport } from './screens/report-rooms.mjs';
import { DiscountReport } from '../shared/discount-screen.mjs';
import { SHIFT_NAMES } from '../shared/shift-name.mjs';
import { KindReport, VoidReport } from './screens/report-sales.mjs';
import { BookingSales, Bookings } from './screens/report-bookings.mjs';
import { Activity } from './screens/report-activity.mjs';
import { ShiftList } from './screens/report-shifts.mjs';
import { GuestLedger, GuestLists } from './screens/report-guests.mjs';
import { Customers } from './screens/customers.mjs';
import { SetupRooms } from './screens/setup-rooms.mjs';
import { SetupAgents, SetupPackages, SetupRates } from './screens/setup-prices.mjs';
import { SetupBusiness } from './screens/setup-business.mjs';
import { SetupPayMethods, SetupTax } from './screens/setup-shared.mjs';
import { SetupStaff } from './screens/setup-staff.mjs';
import { MyAccount } from './screens/my-account.mjs';
import { SetupItems } from './screens/setup-items.mjs';

registerPart({
  id: 'hotel', title: 'Hotel', icon: 'hotel',
  screens: [
    { id: 'desk', title: 'Front desk', roles: DESK, component: Desk, order: 10 },
    { id: 'calendar', title: 'Room calendar', roles: DESK, component: Calendar, order: 20 },
    { id: 'new', title: 'New booking', roles: DESK, component: BookingForm, order: 30 },
    { id: 'bookings', title: 'All bookings', roles: [...DESK, 'Bookkeeper'], component: Bookings, order: 35 },
    { id: 'housekeeping', title: 'Housekeeping', roles: EVERYONE, component: Housekeeping, order: 40 },
    { id: 'shift', title: 'Shift', beside: { pos: SHIFT_NAMES.hotel }, roles: [...DESK, 'Bookkeeper'], component: Shift, order: 50 },
    { id: 'bill', title: 'Bill', roles: [...DESK, 'Bookkeeper'], component: Bill, order: 90, hidden: true },
  ],
});

registerPart({
  id: 'reports', for: 'hotel',
  screens: [
    { id: 'hotel-day', title: 'Hotel day', roles: [...REPORT_READERS, 'Front desk'], component: DayReport, order: 10 },
    { id: 'guests', title: 'Guests of the day', roles: [...REPORT_READERS, 'Front desk'], component: GuestLists, order: 12 },
    { id: 'shifts', title: 'Shifts', roles: REPORT_READERS, component: ShiftList, order: 13 },
    { id: 'room-revenue', title: 'Room revenue', roles: REPORT_READERS, component: RoomRevenue, order: 14 },
    { id: 'sales-kind', title: 'Sales by kind', roles: REPORT_READERS, component: KindReport, order: 16 },
    { id: 'booking-sales', title: 'Sales by booking', roles: REPORT_READERS, component: BookingSales, order: 18 },
    { id: 'guest-ledger', title: 'Guest ledger', roles: REPORT_READERS, component: GuestLedger, order: 20 },
    { id: 'voids', title: 'Voids', roles: REPORT_READERS, component: VoidReport, order: 24 },
    { id: 'agents', title: 'Agent commission', roles: REPORT_READERS, component: AgentReport, order: 26 },
    { id: 'sources', title: 'Where bookings come from', roles: REPORT_READERS, component: SourceReport, order: 28 },
  ],
});

// A senior or PWD card is shown at the front desk and at the till, and the register is one.
registerPart({ id: 'reports', for: ['hotel', 'pos'], screens: [{ id: 'discounts', title: 'Discount register', roles: REPORT_READERS, component: DiscountReport, order: 22 }] });

// A shop and a builder want to know who did what as much as a hotel does.
registerPart({ id: 'reports', screens: [{ id: 'activity', title: 'Activity', roles: ['Supervisor'], component: Activity, order: 30 }] });

const setUp = (id, title, component, order, roles = ['Supervisor']) => ({ id, title, component, order, roles });
const onlyHotel = (...screen) => ({ ...setUp(...screen), for: 'hotel' });

registerPart({
  id: 'setup',
  screens: [
    setUp('customers', 'Customers', Customers, 5, ['Front desk', 'Cashier', 'Supervisor', 'Bookkeeper']),
    setUp('business', 'Business', SetupBusiness, 10, ['Owner']),
    setUp('tax', 'Tax and discounts', SetupTax, 12, ['Supervisor', 'Bookkeeper']),
    setUp('staff', 'Staff', SetupStaff, 14),
    onlyHotel('rooms', 'Rooms', SetupRooms, 20),
    onlyHotel('rates', 'Room prices', SetupRates, 22),
    onlyHotel('packages', 'Packages', SetupPackages, 24),
    onlyHotel('agents', 'Agents', SetupAgents, 26),
    setUp('items', 'Items', SetupItems, 30),
    setUp('my-account', 'My account', MyAccount, 70, null),
    setUp('pay-methods', 'Ways to pay', SetupPayMethods, 40),
  ],
});
