import { html, Notice, Panel, useEffect, useState, sum } from '../../../shell/kit.mjs';
import { anyApprover } from './approver.mjs';
import { pricedSteps } from './price.mjs';
import { Sums } from './sums.mjs';

async function tried(store, ctx, command, input, staff) {
  const attempt = async (given, asks) => {
    const planned = await command(store, given, ctx);
    return { asks, made: await pricedSteps(store, planned.steps), ...planned };
  };
  try {
    return await attempt(input, false);
  } catch (error) {
    const approvedBy = anyApprover(staff);
    if (error.field !== 'approvedBy' || !approvedBy || input.approvedBy) throw error;
    return attempt({ ...input, approvedBy }, true);
  }
}

/** What a change does to the bill, worked out by the command itself without saving: { now, next, asks, result }. asks says that the owner or a supervisor has to agree. */
export function useChange(store, ctx, command, input, lines, staff) {
  const [state, setState] = useState(null);
  const key = input ? JSON.stringify(input) : '';
  useEffect(() => {
    if (!key) { setState(null); return undefined; }
    let on = true;
    const timer = setTimeout(async () => {
      let next;
      try {
        const { asks, steps, made, result } = await tried(store, ctx, command, input, staff);
        const gone = new Set(steps.filter((s) => s.op === 'transition').map((s) => s.id));
        const now = sum(lines.map((l) => l.LineTotal));
        next = { asks, result, now, next: sum(lines.filter((l) => !gone.has(l.id)).map((l) => l.LineTotal)).add(sum(made.map((l) => l.LineTotal))) };
      } catch (error) { next = { error: error.message }; }
      if (on) setState(next);
    }, 200);
    return () => { on = false; clearTimeout(timer); };
  }, [key, command]);
  return state;
}

export const Change = ({ change }) => (!change ? null : change.error ? html`<${Notice} tone="wait" title="This cannot be done yet">${change.error}<//>`
  : html`<${Panel} title="The bill"><${Sums} label="The bill" rows=${[['Charges now', change.now], ['Difference', change.next.sub(change.now), 'note'], ['Charges after', change.next, 'total']]} /><//>`);
