import { isUncertain } from './errors.mjs';

const KEPT_HERE = 'No internet: it is kept on this device and sent by itself later. If it gets a number, that comes then.';
const BEHIND = 'It builds on an entry that was not accepted, so it waits on this device and no list counts it yet. Press "Not accepted" and settle that one first.';

// It must not say saved, for nobody knows yet, and a second entry would be a second sale.
const NOT_YET = {
  title: 'Not saved yet: the server is slow',
  detail: 'What you entered is kept on this device, which keeps trying by itself. Do not enter it a second time. If it gets a number, that comes when it is saved.',
};

const wordsOf = (said) => (typeof said === 'string' ? { title: said } : said ?? {});

function withQueue(said) {
  const message = wordsOf(said);
  return { ...message, detail: [message.detail, KEPT_HERE].filter(Boolean).join(' ') };
}

const behindAnother = ({ title } = {}) => ({ title: title ? `${title}: kept, not sent yet` : 'Kept, not sent yet', detail: BEHIND });

/**
 * Wraps the engine's run. When an answer is lost, nobody knows whether the server saved. The next try of the same command with the
 * same input is given the same ids and the same time, so it builds the same batch and the server answers it once.
 */
export function makeRunner({ submit, ctx, toasts, isSlow = () => false }) {
  const uncertain = new Map();
  const names = new WeakMap();
  let count = 0;
  const nameOf = (command) => {
    if (!names.has(command)) names.set(command, `${command.name}#${count++}`);
    return names.get(command);
  };

  return async function run(command, input = {}, options = {}) {
    const about = `${ctx.tenant.id}|${ctx.user.id}|${nameOf(command)}|${JSON.stringify(input)}`;
    const attempt = uncertain.get(about) ?? { ids: [], now: ctx.now, businessDate: ctx.businessDate };
    let taken = 0;
    const fixed = {
      now: attempt.now,
      businessDate: attempt.businessDate,
      user: ctx.user,
      tenant: ctx.tenant,
      shift: ctx.shift,
      settings: ctx.settings,
      update: ctx.update,
      again: () => { attempt.ids = []; taken = 0; },
      id: () => (attempt.ids[taken] ?? (attempt.ids[taken] = ctx.id()), attempt.ids[taken++]),
    };
    let result;
    try {
      result = await submit(command, input, fixed);
    } catch (error) {
      if (isUncertain(error)) uncertain.set(about, attempt); else uncertain.delete(about);
      throw error;
    }
    uncertain.delete(about);
    const said = typeof options.saved === 'function' ? options.saved(result) : options.saved;
    const slow = result?.queued && isSlow();
    const { key } = result ?? {};
    // Null is for a save that has more of the same after it, which then speaks for all of them.
    if (result?.behind) toasts.info(behindAnother(wordsOf(said)));
    else if (said === null) return result;
    else if (slow) toasts.info({ ...NOT_YET, key });
    else if (said) toasts.good(result?.queued ? { ...withQueue(said), key } : said);
    return result;
  };
}
