import { html, Notice, Panel, useEffect, useState, sum } from '../../../shell/kit.mjs';
import { priceOf } from './price.mjs';
import { Sums } from './sums.mjs';

/** What a change does to the bill, worked out by the command itself without saving. */
export function useChange(store, ctx, command, input, lines) {
  const [state, setState] = useState(null);
  const key = input ? JSON.stringify(input) : '';
  useEffect(() => {
    if (!key) { setState(null); return undefined; }
    let on = true;
    const timer = setTimeout(async () => {
      let next;
      try {
        const made = await priceOf(store, command, input, ctx);
        const { steps } = await command(store, input, ctx);
        const gone = new Set(steps.filter((s) => s.op === 'transition').map((s) => s.id));
        const now = sum(lines.map((l) => l.LineTotal));
        next = { now, next: sum(lines.filter((l) => !gone.has(l.id)).map((l) => l.LineTotal)).add(sum(made.map((l) => l.LineTotal))) };
      } catch (error) { next = { error: error.message }; }
      if (on) setState(next);
    }, 200);
    return () => { on = false; clearTimeout(timer); };
  }, [key, command]);
  return state;
}

export const Change = ({ change }) => (!change ? null : change.error ? html`<${Notice} tone="wait" title="This cannot be done yet">${change.error}<//>`
  : html`<${Panel} title="The bill"><${Sums} label="The bill" rows=${[['Charges now', change.now], ['Difference', change.next.sub(change.now), 'note'], ['Charges after', change.next, 'total']]} /><//>`);
