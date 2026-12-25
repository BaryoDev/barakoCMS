// Cash for a project: which drawer it goes into or comes out of, and the approval of a large amount.
import { html, money, useLoad, useState } from '../../../shell/kit.mjs';
import { CommandError } from '../../../engine/errors.mjs';
import { ApproveDialog, withApproval } from '../../shared/approval-dialog.mjs';
import { CODES } from '../../books/chart.mjs';
import { DrawerChoice, OutOfDrawer } from '../../books/screens/drawer.mjs';
import { costRoom } from '../commands.mjs';

export { useShift } from '../../books/screens/drawer.mjs';

/** Shown only for cash, and only to somebody who has a drawer or may choose one. */
export function CashDrawer({ drawer, means, into = false }) {
  if (means !== 'Cash' || !drawer.shift) return into ? null : html`<${OutOfDrawer} drawer=${drawer} from=${means === 'Cash' ? CODES.cash : ''} />`;
  return html`<${DrawerChoice} drawer=${drawer} label=${into ? 'Into which drawer?' : 'From which drawer?'} />`;
}

const php = (value) => money(value, { currency: true });
const wordsOf = ({ limit, paid }) => `${paid.isZero() ? '' : `You already paid ${php(paid)} for projects today. `}Above ${php(limit)} in a day, the owner or a supervisor is asked to approve.`;

const needsApproval = (room, paidFrom, total) => Boolean(room) && ['Cash', 'Bank', 'EWallet'].includes(paidFrom) && total.cmp(room.left) > 0;

/** What a person may pay at once for projects without asking, and the dialog that asks. What was typed stays in the form behind it. */
export function useLargeCost({ store, ctx, run }) {
  const read = useLoad(async () => ({ room: await costRoom(store, ctx), staff: (await store.list('staff')).map(({ id, data }) => ({ id, ...data })) }), [store]);
  const [asked, setAsked] = useState(null);
  const { room = null, staff = [] } = read.value ?? {};
  /** Runs the command, after an approval when the amount needs one. */
  async function pay(command, input, { total, saved }) {
    const now = await costRoom(store, ctx);
    const go = ({ approvedBy, reason, as = null } = {}) => run(withApproval(command, as), { ...input, approvedBy, approvalReason: reason }, { saved });
    if (!needsApproval(now, input.paidFrom, total)) return go();
    return new Promise((resolve, reject) => { setAsked({ total, room: now, go, resolve, reject }); });
  }
  const stop = () => { asked.reject(new CommandError('Nothing was posted. This amount needs the approval of the owner or a supervisor.')); setAsked(null); };
  const box = asked && html`<${ApproveDialog} ...${{ store, ctx, staff }} title=${`Pay ${php(asked.total)} for this project?`} submitLabel="Approve and post" onYes=${async (who) => asked.resolve(await asked.go(who))} onClose=${stop}>
    <p>${wordsOf(asked.room)}</p><//>`;
  return { box, pay, hint: (paidFrom, total) => needsApproval(room, paidFrom, total) && html`<p class="hint">${wordsOf(room)}</p>` };
}
