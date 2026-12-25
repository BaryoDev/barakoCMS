// Every piece of the kit on one page, with made-up guests and amounts. Only shell.spec.mjs serves it, as /shell/gallery.mjs: it is no part of the product.
import * as kit from './kit.mjs';

const {
  html, useState, Screen, Panel, Stack, Row, Columns, Button, Notice, StatusTag, Empty, Facts, KeyFigures, KeyFigure, Tabs, Stepper,
  TextInput, MoneyInput, QuantityInput, DateInput, DateRange, Select, Choice, Checkbox, SearchPicker, useForm, Form, checkMoney,
  Dialog, useConfirm, useToast, DataTable, TimelineGrid, DayNav, PrintSheet, SheetRows, SheetTable, CsvExport, Icon, money, addDays, showDate, dec,
} = kit;

const GUESTS = ['Maria Reyes', 'Jose Dizon', 'Ana Lim', 'Paolo Garcia', 'Grace Tan', 'Ramon Cruz', 'Ella Navarro', 'Ben Aquino', 'Rosa Mendoza', 'Luis Ramos'];
const ITEMS = [
  { id: 'i1', code: '4800001', title: 'Coffee, brewed', sub: 'Drinks', aside: '90.00', price: '90.00' },
  { id: 'i2', code: '4800002', title: 'Pancit canton', sub: 'Kitchen', aside: '180.00', price: '180.00' },
  { id: 'i3', code: '4800003', title: 'Bottled water 500 ml', sub: 'Drinks', aside: '35.00', price: '35.00' },
  { id: 'i4', code: '4800004', title: 'Bath towel, large', sub: 'Room supplies', aside: '420.00', price: '420.00' },
];
const STATES = [['good', 'Paid'], ['wait', 'Partly paid'], ['bad', 'Overdue'], ['neutral', 'Closed']];

const bill = (i) => ({
  id: `b${i}`, Number: `B-${String(i + 1).padStart(6, '0')}`, Guest: GUESTS[i % GUESTS.length], From: addDays('2026-12-01', i % 24), Nights: String((i % 4) + 1),
  Total: dec('1450.75').mul((i % 7) + 1).toFixed(2), State: STATES[i % 4],
});
const BILLS = Array.from({ length: 6 }, (_, i) => bill(i));
const MANY = Array.from({ length: 650 }, (_, i) => bill(i));
const COLUMNS = [
  { key: 'Number', title: 'Bill' },
  { key: 'Guest', title: 'Guest' },
  { key: 'From', title: 'Arrived', type: 'date' },
  { key: 'Nights', title: 'Nights', type: 'qty', total: true },
  { key: 'Total', title: 'Total', type: 'money', total: true },
  { key: 'State', title: 'Status', value: (r) => r.State[1], render: (r) => html`<${StatusTag} tone=${r.State[0]}>${r.State[1]}<//>` },
];
const LEDGER = [
  { key: 'Account', title: 'Account' },
  { key: 'Debit', title: 'Debit', type: 'money', total: true },
  { key: 'Credit', title: 'Credit', type: 'money', total: true },
];
const LINES = [
  { id: 1, Account: '1010 Cash on hand', Debit: '18420.50', Credit: '' },
  { id: 2, Account: '4010 Room revenue', Debit: '', Credit: '16446.88' },
  { id: 3, Account: '2110 Output VAT', Debit: '', Credit: '1973.62' },
];

const ROOMS = Array.from({ length: 14 }, (_, i) => ({
  id: `r${i}`, label: String(101 + (i % 7) + Math.floor(i / 7) * 100), sub: ['Twin', 'Queen', 'Family'][i % 3], ...(i % 5 === 2 ? { tone: 'wait', note: 'To clean' } : {}),
}));
const TONES = ['good', 'info', 'wait', 'neutral'];
const sampleBars = (start) => ROOMS.flatMap((room, i) => {
  const first = (i * 3) % 5 - 1;
  return [0, 5, 10].map((gap, n) => ({
    id: `${room.id}-${n}`, rowId: room.id, from: addDays(start, first + gap), to: addDays(start, first + gap + 2 + ((i + n) % 3)), label: GUESTS[(i + n * 3) % GUESTS.length], tone: TONES[(i + n) % 4], sub: 'Sample stay',
  }));
});

function Fields() {
  const [v, set] = useState({ name: '', amount: '1250.5', count: '2', day: '2026-12-24', range: { from: '2026-12-24', to: '2026-12-26' }, period: { from: '2026-12-01', to: '2026-12-24' }, kind: '', pay: 'cash', tell: true, item: '' });
  const on = (key) => ({ value: v[key], onValue: (next) => set((old) => ({ ...old, [key]: next })) });
  return html`<${Columns} min=${300}>
    <${Stack}>
      <${TextInput} label="Guest name" hint="As written on the ID" ...${on('name')} />
      <${MoneyInput} label="Amount received" ...${on('amount')} />
      <${QuantityInput} label="Pieces" unit="pc" places=${0} max=${99} buttons ...${on('count')} />
      <${SearchPicker} label="Item" options=${ITEMS} ...${on('item')} create=${{ label: 'Add item', onCreate: (text) => kit.toasts.info(`Would add "${text}"`) }} />
    <//>
    <${Stack}>
      <${DateInput} label="Business day" buttons ...${on('day')} />
      <${DateRange} label="Stay" nights ...${on('range')} />
      <${Select} label="Kind of room" options=${['Twin', 'Queen', 'Family']} ...${on('kind')} />
      <${Checkbox} label="Send to the kitchen" ...${on('tell')} />
    <//>
    <${Stack}>
      <${Choice} label="Paid by" options=${[{ value: 'cash', label: 'Cash' }, { value: 'card', label: 'Card' }, { value: 'wallet', label: 'E-wallet', note: 'Needs a number' }]} ...${on('pay')} />
      <${DateRange} label="Report days" ...${on('period')} />
      <${TextInput} label="With a problem" value="M" error="Type at least two letters." onValue=${() => {}} />
    <//>
  <//>`;
}

function SampleForm() {
  const toast = useToast();
  const form = useForm({
    draft: 'gallery-form',
    initial: { item: '', rate: '', note: '' },
    check: (v) => ({ rate: checkMoney(v.rate, { required: true, min: 1 }) }),
    submit: async (v) => { toast.good({ title: `Charge of PHP ${money(v.rate)} saved, number 000123`, detail: 'A sample. Nothing was stored.', undo: () => toast.info('Charge 000123 taken back') }); },
  });
  const refuse = useForm({ initial: { room: '204' }, submit: async () => { throw Object.assign(new Error('Room 204 is already held on 24 Dec 2026.'), { name: 'StoreError', status: 409 }); } });
  return html`<${Columns} min=${300}>
    <${Form} form=${form} submitLabel="Save charge">
      <${SearchPicker} label="Item" options=${ITEMS} required ...${form.field('item')} />
      <${MoneyInput} label="Amount" required ...${form.field('rate')} />
      <${TextInput} label="Note" multiline ...${form.field('note')} />
    <//>
    <${Form} form=${refuse} submitLabel="Book a taken room"><${TextInput} label="Room" ...${refuse.field('room')} /><//>
  <//>`;
}

function Talking() {
  const [open, setOpen] = useState(false);
  const [paper, setPaper] = useState('');
  const ask = useConfirm();
  const toast = useToast();
  const voidIt = async () => {
    const yes = await ask({ title: 'Void charge 000123?', body: 'It stays in the record, crossed out.', confirmLabel: 'Void charge', danger: true, reason: 'Why is it voided?' });
    if (yes) toast.good(`Charge 000123 voided: ${yes.reason}`); else toast.info('Nothing was voided');
  };
  return html`<${Row}>
      <${Button} main icon="plus" hotkey="F2" onClick=${() => setOpen(true)}>Move room<//>
      <${Button} onClick=${() => toast.good({ title: 'Payment 000045 saved', detail: 'PHP 1,250.50 in cash.', undo: () => toast.info('Payment 000045 taken back') })}>Say it worked<//>
      <${Button} onClick=${() => toast.bad(Object.assign(new Error('Forbidden.'), { status: 403 }))}>Say it failed<//>
      <${Button} danger icon="trash" onClick=${voidIt}>Void charge<//>
      <${Button} icon="print" onClick=${() => setPaper('80mm')}>Till slip<//>
      <${Button} icon="print" onClick=${() => setPaper('A4')}>A4 sheet<//>
      <${CsvExport} name="bills" columns=${COLUMNS} rows=${BILLS} />
      <${Button} quiet>Quiet<//><${Button} busy>Saving<//>
    <//>
    <${Dialog} open=${open} title="Move room" onClose=${() => setOpen(false)} footer=${html`<${Button} onClick=${() => setOpen(false)}>Go back<//><${Button} main onClick=${() => { setOpen(false); toast.good('Maria Reyes moved to room 205'); }}>Move<//>`}>
      <p>Maria Reyes, room 204, until 26 Dec.</p>
      <${Select} label="To room" options=${['205', '206', '301']} value="205" onValue=${() => {}} />
    <//>
    <${PrintSheet} name="guest-bill" open=${paper !== ''} size=${paper} title="Guest bill" number="B-000001" business=${{ name: 'Sample Inn', address: '12 Sample Street, Sample Town' }} onClose=${() => setPaper('')}>
      ${paper === 'A4' ? html`<${SheetTable} columns=${COLUMNS.slice(0, 5)} rows=${BILLS} />` : html`<${SheetRows} rows=${[['2 x Coffee, brewed', '180.00'], ['1 x Pancit canton', '180.00'], ['Total', '360.00', 'strong'], ['Thank you, come again', undefined, 'note']]} />`}
    <//>`;
}

function Calendar({ today }) {
  const [start, setStart] = useState(addDays(today, -2));
  const toast = useToast();
  const [bars] = useState(() => sampleBars(addDays(today, -2)));
  return html`<${Stack} tight>
    <${DayNav} start=${start} days=${14} onStart=${setStart} today=${today} />
    <${TimelineGrid} label="Room calendar" rows=${ROOMS} bars=${bars} start=${start} days=${14} today=${today}
      onOpen=${(bar) => toast.info({ title: `${bar.label}`, detail: `${showDate(bar.from)} to ${showDate(bar.to)}` })}
      onPick=${({ rowId, from, to }) => toast.info({ title: `Room ${ROOMS.find((r) => r.id === rowId).label} is free`, detail: `${showDate(from)} to ${showDate(to)}` })} />
  <//>`;
}

export function Gallery({ ctx }) {
  const [tab, setTab] = useState('short');
  const [step, setStep] = useState(1);
  return html`<${Screen} title="Building blocks" sub="Every piece the screens are made of, with made-up data." wide>
    <${Panel} title="Figures"><${KeyFigures} label="Today">
      <${KeyFigure} label="Rooms in use" value="11 of 14" note="3 leave today" />
      <${KeyFigure} label="Taken in today" value="18420.50" type="money" note="9 payments" />
      <${KeyFigure} label="Still to pay" value="5803" type="money" tone="wait" onClick=${() => setTab('long')} />
      <${KeyFigure} label="Cash short" value="-120" type="money" tone="bad" note="Morning shift" />
    <//><//>
    <${Panel} title="Room calendar"><${Calendar} today=${ctx.businessDate} /><//>
    <${Panel} title="Lists">
      <${Tabs} label="Lists" value=${tab} onValue=${setTab} tabs=${[{ id: 'short', title: 'Short', count: 6 }, { id: 'long', title: 'Long', count: 650 }, { id: 'ledger', title: 'Ledger' }, { id: 'cut', title: 'Cut off' }, { id: 'none', title: 'Empty' }]}>
        ${tab === 'short' && html`<${DataTable} caption="Bills" columns=${COLUMNS} rows=${BILLS} onOpen=${(r) => kit.toasts.info(`Would open ${r.Number}`)} />`}
        ${tab === 'long' && html`<${DataTable} caption="All bills" columns=${COLUMNS} rows=${MANY} sort="-Total" phone="scroll" />`}
        ${tab === 'ledger' && html`<${DataTable} caption="Entry" columns=${LEDGER} rows=${LINES} phone="scroll" />`}
        ${tab === 'cut' && html`<${DataTable} caption="Cut off" columns=${COLUMNS} rows=${BILLS} capped />`}
        ${tab === 'none' && html`<${DataTable} columns=${COLUMNS} rows=${[]} empty=${{ title: 'No bills yet', body: 'A bill starts when a guest checks in.', icon: 'books' }} />`}
      <//>
    <//>
    <${Panel} title="Asking, telling, printing"><${Talking} /><//>
    <${Panel} title="Fields"><${Fields} /><//>
    <${Panel} title="A form that keeps what was typed"><${SampleForm} /><//>
    <${Panel} title="Steps"><${Stepper} steps=${['Guest', 'Room', 'Deposit', 'Confirm']} current=${step} onStep=${setStep} /><${Row}><${Button} onClick=${() => setStep(Math.min(3, step + 1))}>Next<//><//><//>
    <${Panel} title="Notices and tags">
      <${Columns} min=${300}>
        <${Notice} tone="info" title="Good to know">Check-in starts at 2:00 PM.<//><${Notice} tone="good" title="Drawer is right">Counted and expected agree.<//>
        <${Notice} tone="wait" title="Room 103 is not clean yet">Housekeeping has it on the list.<//><${Notice} tone="bad" title="The drawer is short">PHP 120.00 less than expected.<//>
      <//>
      <${Row}>${STATES.map(([tone, words]) => html`<${StatusTag} tone=${tone}>${words}<//>`)}<${StatusTag} tone="info">Arriving<//><//>
      <${Facts} items=${[['Guest', 'Maria Reyes'], ['Room', '204'], ['Leaves', 'Sat 26 Dec 2026'], ['Phone', '0900 000 0000']]} />
      <${Empty} title="No arrivals today" body="Bookings for today appear here." icon="calendar" />
    <//>
    <${Panel} title="Icons"><${Row}>${ICONS.map((name) => html`<${Icon} name=${name} size=${24} label=${name} />`)}<//><//>
  <//>`;
}

const ICONS = ['hotel', 'till', 'stock', 'projects', 'books', 'reports', 'setup', 'plus', 'minus', 'close', 'check', 'warn', 'info', 'clock', 'search', 'left', 'right', 'up', 'down', 'print', 'download', 'copy', 'user', 'menu', 'undo', 'online', 'offline', 'calendar', 'edit', 'trash', 'lock'];
