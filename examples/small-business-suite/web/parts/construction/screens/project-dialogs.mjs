// What is asked before something changes on a project: a payment, the advance, the end of the work, and what follows it.
import { html, Dialog, Form, MoneyInput, Choice, Select, TextInput, DateInput, Notice, useForm, useConfirm, useLoad, checkMoney, dec, showDate, today } from '../../../shell/kit.mjs';
import { billAdvance, cancelEntry, closeProject, collect, completeProject, giveBack, loseProject, releaseRetention, reopenProject, resumeProject } from '../commands.mjs';
import { CashDrawer, useShift } from './cash.mjs';
import { wayOf, waysToPay } from '../ways-to-pay.mjs';
import { Steps, php, typed } from './common.mjs';

/** The ways to pay of the business, and which one the form holds. A form starts with a kind, which stands for the first way of that kind. */
function useWays(store) {
  const ways = useLoad(() => waysToPay(store), [store]).value ?? [];
  const chosen = (method) => ways.find(({ id }) => id === method) ?? ways.find(({ kind }) => kind === wayOf([], method)?.kind);
  return {
    ways, chosen,
    check: ({ method, reference }) => ({ method: !chosen(method) && 'Choose one.', reference: chosen(method)?.needsReference && !reference.trim() && 'Type the reference number.' }),
  };
}

function PaidBy({ of: { ways, chosen }, form }) {
  const field = form.field('method');
  const way = chosen(field.value);
  const given = { label: 'Paid by', required: true, options: ways.map(({ id, name }) => ({ value: id, label: name })), ...field, value: way?.id ?? '' };
  return ways.length <= 6 ? html`<${Choice} ...${given} />` : html`<${Select} ...${given} />`;
}

const ReferenceInput = ({ of: { chosen }, form }) => html`<${TextInput} label="Cheque or reference number" required=${Boolean(chosen(form.values.method)?.needsReference)} ...${form.field('reference')} />`;

export function CollectDialog({ store, ctx, run, project, owed, onClose }) {
  const ways = useWays(store);
  const form = useForm({
    draft: `construction-collect-${project.id}`, initial: { amount: dec(owed).toFixed(2), withheld: '', method: 'Cheque', reference: '', date: ctx.businessDate },
    check: (values) => ({ amount: checkMoney(values.amount, { required: true }), withheld: checkMoney(values.withheld), ...ways.check(values) }),
    submit: async (values) => {
      await run(collect, { project: project.id, ...values, method: ways.chosen(values.method).id }, { saved: ({ result }) => ({ title: `${php(values.amount)} received for ${project.name}`, detail: result.left === 0 ? 'The client owes nothing now.' : `The client still owes ${php(result.left)}.` }) });
      onClose();
    },
  });
  const drawer = useShift(store, ctx);
  const { amount, withheld, method } = form.values;
  const left = dec(owed).sub(typed(amount)).sub(typed(withheld));
  return html`<${Dialog} open title="Payment from the client" onClose=${onClose}><${Form} form=${form} submitLabel=${`Save the payment of ${php(typed(amount))}`} onCancel=${onClose}>
    <${MoneyInput} label="Amount received" big required ...${form.field('amount')} />
    <${MoneyInput} label="Tax the client withheld" hint="Only when the client gives a withholding certificate. It counts as paid." ...${form.field('withheld')} />
    <${Steps} label="What is left" rows=${[{ label: 'The client owes now', value: owed }, { label: left.cmp(0) < 0 ? 'More than is owed' : 'Left to pay after this', value: left.abs(), strong: true }]} />
    ${left.cmp(0) < 0 && html`<${Notice} tone="bad">This is more than the client owes. Lower the amount.<//>`}
    <${PaidBy} of=${ways} form=${form} />
    <${CashDrawer} drawer=${drawer} means=${ways.chosen(method)?.kind} into />
    <${ReferenceInput} of=${ways} form=${form} />
    <${DateInput} label="Date received" required max=${today()} ...${form.field('date')} />
  <//><//>`;
}

/** What the client paid above the contract. What is still owed comes off it first, and only the rest is paid out. */
export function GiveBackDialog({ store, ctx, run, project, overpaid, owed, onClose }) {
  const ways = useWays(store);
  const paidOut = (amount) => typed(amount).sub(dec(owed)).max(dec(0));
  const drawer = useShift(store, ctx);
  const form = useForm({
    initial: { amount: dec(overpaid).toFixed(2), method: 'BankTransfer', reference: '', date: ctx.businessDate },
    check: (values) => ({ amount: checkMoney(values.amount, { required: true, min: '0.01' }), ...(!checkMoney(values.amount) && !paidOut(values.amount).isZero() && ways.check(values)) }),
    submit: async (values) => {
      await run(giveBack, { project: project.id, ...values, method: ways.chosen(values.method)?.id }, { saved: ({ result }) => ({ title: `${php(values.amount)} given back to the client`, detail: result.paid > 0 ? `${php(result.paid)} was paid out.` : 'It came off what the client still owes. No money was paid out.' }) });
      onClose();
    },
  });
  const back = typed(form.values.amount);
  const paid = paidOut(form.values.amount);
  return html`<${Dialog} open title="Give money back to the client" onClose=${onClose}><${Form} form=${form} submitLabel=${paid.isZero() ? 'Take it off what the client owes' : `Pay out ${php(paid)}`} onCancel=${onClose}>
    <${MoneyInput} label="Amount to give back" hint=${`The client was billed ${php(overpaid)} too much.`} required ...${form.field('amount')} />
    <${Steps} label="What is paid out" rows=${[dec(owed).cmp(0) > 0 && { label: 'Taken off what the client still owes', value: back.min(dec(owed)) }, { label: 'Paid out', value: paid, strong: true }]} />
    ${!paid.isZero() && html`<${PaidBy} of=${ways} form=${form} /><${CashDrawer} drawer=${drawer} means=${ways.chosen(form.values.method)?.kind} />
      <${ReferenceInput} of=${ways} form=${form} />`}
    <${DateInput} label="Date" required max=${today()} ...${form.field('date')} />
  <//><//>`;
}

export function AdvanceDialog({ ctx, run, project, agreed, onClose }) {
  const form = useForm({
    initial: { amount: dec(agreed).toFixed(2), date: ctx.businessDate }, check: ({ amount }) => ({ amount: checkMoney(amount, { required: true, min: '0.01' }) }),
    submit: async (values) => {
      await run(billAdvance, { project: project.id, ...values }, { saved: { title: `Advance of ${php(values.amount)} billed`, detail: 'Print its statement from the list of billings.' } });
      onClose();
    },
  });
  return html`<${Dialog} open title="Bill the advance payment" onClose=${onClose}><${Form} form=${form} submitLabel="Bill the advance" onCancel=${onClose}>
    <${MoneyInput} label="Amount" hint="As agreed in the contract. It is taken back little by little from the progress billings." required ...${form.field('amount')} />
    <${DateInput} label="Date" required max=${today()} ...${form.field('date')} />
  <//><//>`;
}

export function CompleteDialog({ ctx, run, project, onClose }) {
  const form = useForm({
    initial: { date: ctx.businessDate },
    submit: async ({ date }) => {
      await run(completeProject, { project: project.id, date }, { saved: ({ result }) => ({ title: `${project.name}: the work is finished`, detail: result.warnings.length > 0 ? result.warnings.join(' ') : 'The retention can be released now.' }) });
      onClose();
    },
  });
  return html`<${Dialog} open title="Mark the work as finished" size="small" onClose=${onClose}><${Form} form=${form} submitLabel="The work is finished" onCancel=${onClose}>
    <${DateInput} label="Finished on" required max=${today()} ...${form.field('date')} />
  <//><//>`;
}

function releaseQuestion({ position: { retentionHeld, advanceLeft }, unbilled }, of) {
  const taken = dec(retentionHeld).min(dec(advanceLeft));
  const billed = php(dec(retentionHeld).sub(taken));
  const body = [
    taken.isZero() ? `The client is billed ${billed}, the whole retention held. This is done once.` : `The retention is ${php(retentionHeld)}. ${php(taken)} of it takes back what is left of the advance, so the client is billed ${billed}. This is done once.`,
    unbilled > 0 ? `${php(unbilled)} of approved work is not billed yet, and cannot be billed after this.` : 'No extra work can be billed on this project after this.',
  ];
  return [{ title: 'Release the retention?', body: body.join(' '), confirmLabel: `Bill ${billed}`, danger: unbilled > 0 }, releaseRetention, of, { title: `Retention of ${php(retentionHeld)} released`, detail: taken.eq(dec(retentionHeld)) ? 'All of it went against the advance, so the client has nothing to pay for it.' : 'Record the payment when the client pays.' }];
}

/** The changes that need only a yes, and sometimes a reason. */
export function useProjectSteps({ run, project, act }) {
  const ask = useConfirm();
  const step = (question, command, input, saved) => async () => {
    const yes = await ask(question);
    if (yes) await act.go(() => run(command, { ...input, ...(yes.reason && { reason: yes.reason }) }, { saved }));
  };
  const of = { project: project.id };
  return {
    release: (summary) => step(...releaseQuestion(summary, of)),
    close: ({ unbilled }) => step(unbilled > 0
      ? { title: `Close ${project.name} without billing everything?`, body: `${php(unbilled)} of approved work was never billed. After this it is left out for good.`, confirmLabel: `Close it without the ${php(unbilled)}`, danger: true }
      : { title: `Close ${project.name}?`, body: 'Nothing more can be posted to it after this.', confirmLabel: 'Close the project' }, closeProject, { ...of, leaveUnbilled: unbilled > 0 }, { title: `${project.name} is closed`, detail: 'Its figures stay in the reports. The owner can open it again.' }),
    reopen: step({ title: `Open ${project.name} again?`, body: 'Billings, payments and costs can then be posted to it until it is closed again.', confirmLabel: 'Open it again', reason: 'Why is it opened again?' }, reopenProject, of, { title: `${project.name} is open again` }),
    lose: step({ title: 'The bid was not won?', body: 'The project moves to the closed list with its quotations.', confirmLabel: 'It was not won', danger: true, reason: 'Why was it not won?' }, loseProject, of, { title: `${project.name} is marked as not won` }),
    resume: step({ title: 'Go on with the work?', body: 'The project becomes ongoing again.', confirmLabel: 'Go on', reason: 'Why does the work go on?' }, resumeProject, of, { title: `${project.name} is ongoing again` }),
    cancel: (entry) => step({ title: `Cancel ${entry.number}?`, body: `${entry.description} of ${showDate(entry.date)}. An entry with the opposite amounts is posted ${entry.date > today() ? 'on the same date' : 'today'} and both stay in the list.`, confirmLabel: 'Cancel it', danger: true, reason: 'Why is it cancelled?' }, cancelEntry, { entry: entry.id }, { title: `${entry.number} is cancelled`, detail: 'What the client owes is worked out again.' }),
  };
}
