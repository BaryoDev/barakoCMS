import { html, Button, Notice, useKept } from '../../shell/kit.mjs';

// The days last chosen on a report. The next report starts with them, says so, and offers the usual days. They end with the day of work and with the person.
let carried = {};

const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

/** Days of a report: [value, set, note]. `kind` is 'range' or 'day'. Show the note right under the boxes, because the days may not be the usual ones. */
export function useReportDays(ctx, kind, usual, usualWords) {
  const owner = `${ctx.tenant.id}|${ctx.user.id}|${ctx.businessDate}`;
  if (carried.owner !== owner) carried = { owner };
  const [state, keep] = useKept(`report-${kind}`, () => ({ value: carried[kind] ?? usual, isCarried: Boolean(carried[kind]) }));
  const set = (value) => { carried[kind] = value; keep({ value, isCarried: false }); };
  const note = state.isCarried && !same(state.value, usual) && html`<${Notice} tone="info" title=${`${kind === 'range' ? 'These are the days' : 'This is the day'} you chose on another report`}
    action=${html`<${Button} onClick=${() => { delete carried[kind]; keep({ value: usual, isCarried: false }); }}>${usualWords}<//>`} />`;
  return [state.value, set, note];
}

export const monthSoFar = (ctx) => ({ from: `${ctx.businessDate.slice(0, 8)}01`, to: ctx.businessDate });
export const useReportRange = (ctx) => useReportDays(ctx, 'range', monthSoFar(ctx), 'Show this month');
export const useReportDay = (ctx) => useReportDays(ctx, 'day', ctx.businessDate, 'Show today');
