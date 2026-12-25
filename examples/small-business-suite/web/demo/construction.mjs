// A made-up contractor with one finished house and one covered court still being built, made with the same commands the screens use.
import { CODES } from '../parts/books/chart.mjs';
import { closeMonth, closeYear, depositToBank, openingBalances, payVoucher, setUpChart } from '../parts/books/commands.mjs';
import {
  acceptEstimate, addCost, addLabourDay, addWorker, billAdvance, billProgress, closeProject, collect, completeProject, createEstimate, createProject, postDay,
  releaseRetention, reviseEstimate, saveUnitCost, sendEstimate, setDayRate,
} from '../parts/construction/commands.mjs';
import { addSupplier, paySupplier, postDay as postStockDay } from '../parts/inventory/commands.mjs';
import { contractLedger } from '../parts/construction/reports.mjs';
import { dec } from '../engine/decimal.mjs';
import { addDays, today as todayInManila, weekdayOf } from '../shell/dates.mjs';

const FIRST_DAY = -150;
const VAT = 0.12;
const BUSINESS = {
  Name: 'Kalachuchi Builders', Address: '27 Kalachuchi Road, Tagbilaran City, Bohol', Phone: '038 555 0163', Kind: 'Construction', PrintFooter: 'Prices are good for thirty days.',
};
const TAX = { EffectiveFrom: '2024-01-01', VatRegistered: true, VatRate: VAT, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' };
const WAYS_TO_PAY = [['Cash', 'Cash', false], ['Cheque', 'Cheque', false], ['Bank transfer', 'BankTransfer', true], ['E-wallet', 'EWallet', true]];
const STAFF = [['Rogelio Tampus', 'Owner'], ['Ana Lituanas', 'Supervisor'], ['Dodong Balili', 'Site engineer'], ['Grace Omila', 'Bookkeeper']];
const OPENING = [
  [CODES.cash, 35000, 0], [CODES.bank, 900000, 0], [CODES.equipment, 640000, 0], [CODES.accumulatedDepreciation, 0, 120000], [CODES.payable, 0, 85000], [CODES.loansPayable, 0, 300000],
];

const helper = (qty) => ({ name: 'Helper', unit: 'day', qty, rate: 600 });
const skilled = (name, rate = 800) => ({ name, unit: 'day', qty: 1, rate });
const material = (name, unit, qty, rate, waste) => ({ name, unit, qty, rate, waste });
const BUILD_UPS = [
  { code: 'EXC', name: 'Excavation by hand', division: 'Earthworks', unit: 'cu m', output: 6, labour: [helper(4)] },
  { code: 'GRV', name: 'Gravel bedding', division: 'Earthworks', unit: 'cu m', output: 8, materials: [material('Gravel', 'cu m', 1, 1400, 5)], labour: [helper(3)] },
  {
    code: 'CONC', name: 'Structural concrete', division: 'Concrete works', unit: 'cu m', output: 4, equipment: [{ name: 'Concrete mixer', unit: 'day', qty: 1, rate: 1500 }],
    materials: [material('Cement', 'bag', 9, 260), material('Sand', 'cu m', 0.5, 1200), material('Gravel', 'cu m', 1, 1400, 5)], labour: [skilled('Mason'), helper(4)],
  },
  { code: 'RSB', name: 'Reinforcing bars', division: 'Concrete works', unit: 'kg', output: 200, materials: [material('Deformed bars', 'kg', 1, 52, 5), material('Tie wire', 'kg', 0.015, 85)], labour: [skilled('Steelman'), helper(2)] },
  { code: 'FRM', name: 'Formworks', division: 'Concrete works', unit: 'sq m', output: 12, materials: [material('Plywood', 'sheet', 0.35, 680), material('Lumber', 'bd ft', 6, 45), material('Nails', 'kg', 0.15, 75)], labour: [skilled('Carpenter'), helper(2)] },
  { code: 'CHB', name: 'Hollow block wall, 100 mm', division: 'Masonry', unit: 'sq m', output: 10, materials: [material('Hollow blocks', 'piece', 12.5, 16, 5), material('Cement', 'bag', 0.52, 260), material('Sand', 'cu m', 0.044, 1200)], labour: [skilled('Mason'), helper(2)] },
  { code: 'PLS', name: 'Plastering', division: 'Masonry', unit: 'sq m', output: 14, materials: [material('Cement', 'bag', 0.2, 260), material('Sand', 'cu m', 0.017, 1200)], labour: [skilled('Mason'), helper(1)] },
  { code: 'ROF', name: 'Metal roofing with purlins', division: 'Roofing', unit: 'sq m', output: 15, materials: [material('Roofing sheet', 'sq m', 1, 420, 10), material('Purlins', 'kg', 3.2, 68)], labour: [skilled('Roofer', 900), helper(2)] },
  { code: 'TIL', name: 'Floor tiles', division: 'Finishes', unit: 'sq m', output: 8, materials: [material('Tiles', 'sq m', 1, 480, 7), material('Cement', 'bag', 0.3, 260)], labour: [skilled('Tile setter', 900), helper(1)] },
  { code: 'PNT', name: 'Painting, two coats', division: 'Finishes', unit: 'sq m', output: 30, materials: [material('Paint', 'litre', 0.35, 210), material('Putty', 'kg', 0.1, 60)], labour: [skilled('Painter'), helper(1)] },
].map((row) => ({ minorTools: 0.1, ...row }));

const lot = (division, description, cost) => ({ division, description, unit: 'lot', qty: 1, ...cost });
const HOUSE = [
  lot('General', 'Mobilization and temporary facilities', { equipment: 35000 }), ['EXC', 38], ['GRV', 6.5], ['CONC', 42], ['RSB', 4200], ['FRM', 260], ['CHB', 310], ['PLS', 620], ['ROF', 118], ['TIL', 96], ['PNT', 620],
  lot('Finishes', 'Doors and windows', { subcontract: 145000 }), lot('Utilities', 'Plumbing', { subcontract: 98000 }), lot('Utilities', 'Electrical works', { subcontract: 112000 }),
];
const FENCE = [['EXC', 9], ['CONC', 4.5], ['RSB', 380], ['CHB', 64], ['PLS', 128]];
const COURT = [
  lot('General', 'Mobilization and temporary facilities', { equipment: 40000 }), ['EXC', 60], ['GRV', 14], ['CONC', 65], ['RSB', 5200], ['FRM', 120],
  lot('Structural steel', 'Steel columns and trusses', { subcontract: 820000 }), ['ROF', 480], ['PNT', 300], lot('Utilities', 'Lighting', { subcontract: 95000 }),
];
const BLEACHERS = [['CONC', 6], ['RSB', 420], ['FRM', 48]];
const CREW_A = [['Pedro Ramos', 'Mason', 800], ['Lando Suarez', 'Carpenter', 800], ['Berto Mejia', 'Steelman', 800], ['Jomar Cuizon', 'Helper', 600], ['Nilo Abing', 'Helper', 600], ['Rico Datu', 'Helper', 600]];
const CREW_B = [['Efren Basalo', 'Mason', 800], ['Totoy Lagura', 'Steelman', 800], ['Arnel Pilapil', 'Helper', 600], ['Dante Gomez', 'Helper', 600]];
const DAYS_TO_PAY = 25;
const SUPPLIERS = { EXC: 'Bohol Aggregates Sample', GRV: 'Bohol Aggregates Sample', default: 'Mabini Hardware Sample' };

// The percent of each work item done by the end of each stretch of work: [first day, last day, percents in the order of the items].
const HOUSE_WORK = [
  [-135, -108, [50, 100, 100, 60, 60, 50, 0, 0, 0, 0, 0, 0, 0, 0]],
  [-106, -80, [80, 100, 100, 100, 100, 100, 90, 20, 100, 0, 0, 0, 60, 50]],
  [-77, -46, Array(19).fill(100)],
];
const COURT_WORK = [[-56, -30, [50, 100, 100, 70, 70, 80, 25, 0, 0, 0]], [-28, -8, [70, 100, 100, 100, 100, 100, 60, 0, 0, 0]], [-6, 6, [80, 100, 100, 100, 100, 100, 80, 30, 0, 0]]];

const MONTHLY = {
  5: { payee: 'Tirol Realty', purpose: 'Office rent', account: CODES.rent, amount: 12000, inputVat: 1440 }, 15: { payee: 'Office staff', purpose: 'Salaries, first half', account: CODES.salaries, amount: 24000 },
  20: { payee: 'Utilities', purpose: 'Light, water and internet', account: CODES.utilities, amount: 5350, inputVat: 642 }, 25: { payee: 'Rogelio Tampus', purpose: 'Owner drawings', account: CODES.ownerDrawings, amount: 20000 },
  28: { payee: 'Office staff', purpose: 'Salaries, second half', account: CODES.salaries, amount: 24000 },
};

/** Ids that are the same every time for the same day, so that two builds are alike. */
function idMaker(day) {
  const start = day.replaceAll('-', '');
  let count = 0;
  return () => `${start}-c057-4000-a000-${(++count).toString(16).padStart(12, '0')}`;
}

/** Adds the sample contractor to an empty store. Gives the two projects for the screens to start with. */
export async function buildConstruction(store, { today = todayInManila(), users = [] } = {}) {
  const site = new Site(store, today, users);
  await site.setUp();
  for (let day = FIRST_DAY; day <= 0; day++) await site.day(day);
  return { businessDate: today, finished: site.house.project, running: site.court.project, pendingVariation: site.court.pending };
}

class Site {
  constructor(store, today, users) {
    Object.assign(this, { store, today, users, house: { crew: [], work: HOUSE_WORK }, court: { crew: [], work: COURT_WORK }, suppliers: new Map(), bills: [], wages: 0 });
    this.ctx = { id: idMaker(today), user: { id: store.user?.id ?? 'demo', name: 'Rogelio Tampus', role: 'Owner' }, shift: null, settings: {} };
    this.setDay(FIRST_DAY);
  }

  setDay(offset) {
    this.offset = offset;
    this.ctx.businessDate = addDays(this.today, offset);
    this.ctx.now = new Date(`${this.ctx.businessDate}T17:00:00+08:00`);
  }

  async run(command, input = {}) {
    const { steps, key, result } = await command(this.store, input, this.ctx);
    if (steps.length > 0) await this.store.batch(steps, { key });
    return result;
  }

  async setUp() {
    const create = (contentType, data) => ({ op: 'create', contentType, id: this.ctx.id(), data });
    const steps = [create('taxSetting', TAX), ...STAFF.map(([Name, Position], i) => create('staff', { Name, Position, UserId: this.signInOf(Position, i), Role: Position, SignIn: Name.split(' ')[0].toLowerCase() }))];
    if ((await this.store.list('business')).length === 0) steps.unshift(create('business', BUSINESS));
    if ((await this.store.list('payMethod')).length === 0) steps.push(...WAYS_TO_PAY.map(([Name, Kind, NeedsReference], i) => create('payMethod', { Name, Kind, NeedsReference, Sort: i + 1 })));
    await this.store.batch(steps, { key: this.ctx.id() });
    await this.run(setUpChart);
    await this.run(openingBalances, { lines: OPENING.map(([account, debit, credit]) => ({ account, debit, credit })) });
    this.buildUps = new Map();
    for (const buildUp of BUILD_UPS) this.buildUps.set(buildUp.code, { ...buildUp, id: (await this.run(saveUnitCost, buildUp)).id });
    for (const [job, crew] of [[this.house, CREW_A], [this.court, CREW_B]]) for (const [name, trade, dayRate] of crew) job.crew.push((await this.run(addWorker, { name, trade, dayRate })).id);
  }

  /** What the server lets a person do goes by their staff entry, so each one is linked to the practice user of that position. */
  signInOf(position, i) {
    return (i === 0 && this.store.user?.id) || this.users.find((user) => user.role === position)?.id;
  }

  /** The supplier of this name, added the first time something is bought there. */
  async supplier(name) {
    if (!this.suppliers.has(name)) this.suppliers.set(name, (await this.run(addSupplier, { name, chargesVat: true, termsDays: DAYS_TO_PAY })).id);
    return this.suppliers.get(name);
  }

  items(list) {
    return list.map((row) => {
      if (!Array.isArray(row)) return row;
      const { id, name, division, unit } = this.buildUps.get(row[0]);
      return { unitCost: id, description: name, division, unit, qty: row[1] };
    });
  }

  async day(offset) {
    this.setDay(offset);
    await this.events[offset]?.call(this);
    for (const job of [this.house, this.court]) await this.work(job);
    await this.office();
    await this.run(postDay);
    await this.run(postStockDay, { date: this.ctx.businessDate });
    if (Number(this.ctx.businessDate.slice(8)) === 10) await this.closeLastMonth();
  }

  events = {
    [-148]: async function quoteHouse() {
      const { id } = await this.run(createProject, {
        name: 'Two-storey house, Dao', location: 'Dao District, Tagbilaran City', scope: 'Two-storey house of 96 square metres', customer: { LastName: 'Salvaleon', FirstName: 'Marivic', Phone: '0917 555 0191', Address: 'Tagbilaran City' },
      });
      this.house.project = id;
      const { id: first } = await this.run(createEstimate, { project: id, items: this.items(HOUSE), overheadRate: 0.08, contingencyRate: 0.03, profitRate: 0.12, terms: '15 percent on signing, the rest by progress.' });
      await this.run(sendEstimate, { estimate: first });
      this.house.quoted = first;
    },
    async [-144]() {
      this.house.quoted = (await this.run(reviseEstimate, { estimate: this.house.quoted, profitRate: 0.1 })).id;
      await this.run(sendEstimate, { estimate: this.house.quoted });
    },
    async [-140]() { await this.sign(this.house, { startDate: this.day_(-136), targetDate: this.day_(-40) }); },
    async [-137]() { await this.receive(this.house); },
    async [-107]() { await this.bill(this.house, 0); },
    async [-98]() { await this.receive(this.house); },
    async [-79]() { await this.bill(this.house, 1); },
    async [-78]() {
      const { id, items } = await this.run(createEstimate, { project: this.house.project, kind: 'Variation', title: 'Perimeter fence', items: this.items(FENCE) });
      await this.run(sendEstimate, { estimate: id });
      await this.run(acceptEstimate, { estimate: id });
      await this.learn(this.house, items);
    },
    async [-70]() { await this.receive(this.house); },
    async [-66]() {
      const { id } = await this.run(createProject, { name: 'Covered court, Cogon', location: 'Cogon District, Tagbilaran City', scope: 'Covered court of 480 square metres', customer: { LastName: 'Homeowners Association', Company: 'Cogon Homeowners Sample Association' } });
      this.court.project = id;
      this.court.quoted = (await this.run(createEstimate, { project: id, items: this.items(COURT), overheadRate: 0.09, contingencyRate: 0.03, profitRate: 0.1 })).id;
      await this.run(sendEstimate, { estimate: this.court.quoted });
    },
    async [-60]() {
      await this.sign(this.court, { startDate: this.day_(-57), targetDate: this.day_(60) });
      await this.run(setDayRate, { worker: this.house.crew[0], dayRate: 850 });
    },
    async [-57]() { await this.receive(this.court); },
    async [-44]() { await this.bill(this.house, 2); },
    async [-43]() { await this.run(completeProject, { project: this.house.project }); },
    async [-34]() { await this.receive(this.house); },
    async [-30]() { await this.run(releaseRetention, { project: this.house.project }); },
    async [-29]() { await this.bill(this.court, 0); },
    async [-21]() { await this.receive(this.court, 150000); },
    async [-20]() { await this.receive(this.house); },
    async [-18]() { await this.run(closeProject, { project: this.house.project }); },
    async [-7]() { await this.bill(this.court, 1); },
    async [-3]() {
      this.court.pending = (await this.run(createEstimate, { project: this.court.project, kind: 'Variation', title: 'Bleachers', items: this.items(BLEACHERS) })).id;
      await this.run(sendEstimate, { estimate: this.court.pending });
    },
  };

  day_(offset) {
    return addDays(this.today, offset);
  }

  async sign(job, dates) {
    await this.run(acceptEstimate, { estimate: job.quoted, retentionRate: 0.1, advanceRate: 0.15, ...dates });
    const items = await this.store.list('estimateItem', { where: { Estimate: job.quoted } });
    await this.learn(job, items.sort((a, b) => a.data.Sort - b.data.Sort).map((item) => item.id));
    await this.run(billAdvance, { project: job.project });
  }

  /** Keeps what the job needs to know of its work items: the budget, and the labour spent so far. */
  async learn(job, ids) {
    const items = await Promise.all(ids.map((id) => this.store.get(id)));
    job.items = [...(job.items ?? []), ...items.map(({ id, data }) => ({ id, data, code: [...this.buildUps.values()].find((row) => row.id === data.UnitCost)?.code, labour: 0 }))];
  }

  async bill(job, stretch) {
    const percents = job.work[stretch][2];
    await this.run(billProgress, { project: job.project, percents: job.items.map(({ id }, index) => ({ item: id, percent: percents[index] ?? 0 })) });
  }

  /** The client pays by cheque and keeps two percent of the amount without VAT, against a certificate. */
  async receive(job, unpaid = 0) {
    const { totals, rows } = await contractLedger(this.store, { project: job.project });
    const last = rows.filter((row) => row.gross > 0 && row.kind === 'Progress').at(-1);
    const withheld = last && rows.at(-1) === last ? dec(last.gross).sub(dec(last.vat)).mul(dec(0.02)).round(2) : dec(0);
    const amount = dec(totals.owed).sub(withheld).sub(dec(unpaid));
    await this.run(collect, { project: job.project, amount: amount.toNumber(), withheld: withheld.toNumber(), method: 'Cheque', reference: `CHK-${1000 + rows.length}` });
    await this.run(depositToBank, { from: 'Cheque', amount: amount.toNumber(), bank: 'Sample Bank', reference: `DS-${2000 + rows.length}` });
  }

  async work(job) {
    const at = job.work.findIndex(([from, to]) => this.offset >= from && this.offset <= to);
    if (at < 0) return;
    const [from, , done] = job.work[at];
    const before = job.work[at - 1]?.[2] ?? [];
    const share = (index) => ((done[index] ?? 0) - (before[index] ?? 0)) / 100;
    const active = job.items.map((item, index) => ({ item, share: share(index), done: done[index] ?? 0 })).filter((row) => row.share > 0);
    const turn = active[this.offset - from];
    if (turn) await this.buy(job, turn);
    if (weekdayOf(this.ctx.businessDate) !== 0) await this.labour(job, active.filter(({ item }) => item.data.BudgetLabour > 0));
  }

  /** Materials, equipment and subcontractors of one work item for this stretch, a little above or below the budget. */
  async buy(job, { item, share }) {
    const { data, code } = item;
    const drift = 0.94 + (data.Sort % 5) * 0.03;
    const cost = async (kind, { party, ...more }) => {
      const supplier = await this.supplier(party);
      const { paid } = await this.run(addCost, { project: job.project, workItem: item.id, kind, vatRate: VAT, paidFrom: 'Payable', supplier, ...more });
      this.bills.push({ supplier, amount: paid, due: this.offset + DAYS_TO_PAY });
    };
    for (const line of this.buildUps.get(code)?.materials ?? []) {
      const qty = Math.ceil(line.qty * (1 + (line.waste ?? 0) / 100) * data.Qty * share * 10) / 10;
      await cost('Material', { description: line.name, unit: line.unit, qty, rate: Math.round(line.rate * (1 + VAT) * drift * 100) / 100, party: SUPPLIERS[code] ?? SUPPLIERS.default });
    }
    const lump = (amount) => Math.round(amount * share * (1 + VAT) * drift * 100) / 100;
    if (data.BudgetEquipment > 1000) await cost('Equipment', { description: `Equipment, ${data.Description}`, rate: lump(data.BudgetEquipment), party: 'Rental Yard Sample' });
    if (data.BudgetSubcontract > 0) await cost('Subcontract', { description: data.Description, rate: lump(data.BudgetSubcontract), party: `${data.Description} subcontractor` });
  }

  /** The crew works where most of the labour budget is still unspent. */
  async labour(job, active) {
    if (active.length === 0) return;
    const left = ({ item, done }) => (item.data.BudgetLabour * done) / 100 - item.labour;
    const target = active.reduce((best, row) => (left(row) > left(best) ? row : best));
    const { cost } = await this.run(addLabourDay, { project: job.project, rows: job.crew.map((worker) => ({ worker, workItem: target.item.id })) });
    target.item.labour += cost;
    this.wages += cost;
  }

  async transfer() {
    this.method ??= (await this.store.list('payMethod')).find(({ data }) => data.Kind === 'BankTransfer').id;
    return this.method;
  }

  /** Wages on Saturday, suppliers when their bills fall due, and what the office pays every month. */
  async office() {
    const fromBank = (input) => this.run(payVoucher, { paidFrom: CODES.bank, ...input });
    if (weekdayOf(this.ctx.businessDate) === 6 && this.wages > 0) {
      await fromBank({ payee: 'Site crews', purpose: 'Wages for the week', account: CODES.wagesPayable, amount: this.wages });
      this.wages = 0;
    }
    if (this.offset === -145) await fromBank({ payee: SUPPLIERS.default, purpose: 'Bills from before', account: CODES.payable, amount: 85000 });
    const due = this.bills.filter((bill) => bill.due <= this.offset);
    this.bills = this.bills.filter((bill) => bill.due > this.offset);
    for (const supplier of new Set(due.map((bill) => bill.supplier))) {
      const amount = due.filter((bill) => bill.supplier === supplier).reduce((sum, bill) => sum.add(dec(bill.amount)), dec(0));
      await this.run(paySupplier, { supplier, amount: amount.toNumber(), method: await this.transfer(), reference: `TR-${this.day_(0).replaceAll('-', '')}${this.offset + 200}` });
    }
    const monthly = MONTHLY[Number(this.ctx.businessDate.slice(8))];
    if (monthly) await fromBank(monthly);
  }

  async closeLastMonth() {
    const period = addDays(`${this.ctx.businessDate.slice(0, 7)}-01`, -1).slice(0, 7);
    if (period < this.day_(FIRST_DAY).slice(0, 7)) return;
    if (period.endsWith('-12')) await this.run(closeYear, { year: period.slice(0, 4) });
    await this.run(closeMonth, { period });
  }
}
