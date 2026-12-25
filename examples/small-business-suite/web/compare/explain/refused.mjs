// The answer when the suite refuses the facts, or cannot read them: no figure, and the reason. A reason is only given when it is shown to be the cause.
// With the wrong facts set right the suite answers, and with only this one left wrong it does not. Any other refusal is told without a reason.
import { setRight, wrongIn } from './facts.mjs';
import { differing } from './hotel-answer.mjs';

const suite = (text) => ({ text, right: 'suite' });

export const REFUSED_REASONS = {
  factBelowZero: suite('An amount or a number in these facts is below zero where the suite takes none, so it is not accepted and there is no figure from it.'),
  factTooLarge: suite('An amount or a number in these facts is larger than the suite takes, so it is not accepted and there is no figure from it.'),
  factTooFine: suite('An amount or a number in these facts has more decimals than the suite takes, so it is not accepted as it stands.'),
  factNotWhole: suite('Something in these facts that is counted in whole numbers is not a whole number, so it is not accepted.'),
  factNotANumber: suite('In these facts there is nothing, or something else, where a number has to be, so it is not accepted and nothing is worked out from it.'),
  factNoName: suite('A name or a note in these facts is missing or is not text, so it is not accepted.'),
  factNoDate: suite('A date or a time in these facts is missing or does not exist, so it is not accepted.'),
  factOtherWord: suite('A choice in these facts, such as the way of paying, is missing or is not one the suite has, so it is not accepted.'),
  factNoList: suite('A whole part of these facts is missing, so there is nothing to work with.'),
};

const NOT_FOUND = 'causeNotFound';
const isRefusal = (error) => error.name === 'CommandError' || (error.name === 'StoreError' && error.status < 500);

async function tried(work, facts) {
  try {
    return { answer: await work(facts) };
  } catch (error) {
    return { error };
  }
}

const unexplained = (answer) => differing(answer).filter((field) => [undefined, NOT_FOUND].includes(answer.reasons[field]));
const isSound = ({ answer }) => Boolean(answer) && unexplained(answer).length === 0;

/** The one kind of wrong fact that is enough for the refusal, or null. */
async function causeIn(work, shape, facts) {
  const wrong = wrongIn(shape, facts);
  if (wrong.length === 0 || !isSound(await tried(work, setRight(shape, facts)))) return null;
  if (wrong.length === 1) return wrong[0];
  for (const reason of wrong) if (!isSound(await tried(work, setRight(shape, facts, reason)))) return reason;
  return null;
}

/** What the earlier method gives. Facts it cannot read either leave each field empty. */
async function earlierOf(earlier, shape, facts) {
  const own = await tried(earlier, facts);
  if (own.answer) return own.answer;
  const { answer, error } = await tried(earlier, setRight(shape, facts));
  if (error) throw error;
  return Object.fromEntries(Object.keys(answer).map((field) => [field, null]));
}

/** `work` gives the whole answer to the facts, and `earlier` only that of the earlier method. A refusal nobody can explain is told in `refused`. */
export async function answerTo({ work, earlier, shape }, facts) {
  const first = await tried(work, facts);
  if (isSound(first)) return first.answer;
  const cause = await causeIn(work, shape, facts);
  if (first.answer) {
    const reasons = cause ? Object.fromEntries(unexplained(first.answer).map((field) => [field, cause])) : {};
    return { ...first.answer, reasons: { ...first.answer.reasons, ...reasons } };
  }
  if (!cause && !isRefusal(first.error)) throw first.error;
  const before = await earlierOf(earlier, shape, facts);
  const answer = { earlier: before, suite: Object.fromEntries(Object.keys(before).map((field) => [field, field === 'accepted' ? 'no' : null])) };
  if (!cause) return { ...answer, reasons: {}, refused: first.error.message };
  return { ...answer, reasons: Object.fromEntries(differing(answer).map((field) => [field, cause])) };
}
