// The server says which of its rules allows a value only once, by the name of the rule. This is what each means to the person at the desk.
const RULE = /^The rule '([^']+)' on '([^']+)' allows one entry per value/;
const NAME = 'Another entry already has this name. Choose another name, or use the one that is there.';
const CODE = 'Another entry already has this code. Choose another code.';
const DAY = 'There is already an entry that starts on this day. Choose another day.';
const PLACE = 'Somebody else saved on the same record at the same moment. Nothing of yours was kept. Look at it again, then enter it once more if it is still right.';
const BACK = 'This was already taken back.';

const RULES = {
  OneName: NAME, OneNamePerItem: NAME, OneNamePerRoomType: NAME, OneCode: CODE, OneRatePerDay: DAY,
  OneBarcode: 'Another item already has this barcode.',
  OneDefaultPerRoomType: 'This room type already has a normal price. Take the mark off that one first.',
  OneSupplierInvoice: 'This invoice of the supplier was already entered.',
  OncePerMonth: 'This month is already closed.',
  OneKindInside: 'It is already written what is inside this pack. Change that one instead.',
  OneContract: 'This project already has an estimate the client agreed to.',
  OncePerItem: 'This item already has its own terms. Change those instead.',
};
// Here somebody else was a moment earlier, so looking again tells what is left to do.
const RACES = {
  OneGuestPerRoomNight: 'That room was just taken for one of these nights. Choose another room or other days.',
  OneGuestPerRoom: 'Somebody is still checked in to that room. Check them out first, or choose another room.',
  OneTurnPerBill: PLACE, OneTurnPerShift: PLACE,
  OneOpenShiftPerDrawer: 'This drawer already has an open shift. Close it first.',
  OneOpenShiftPerPersonAndDay: 'You already have an open shift for this day. Close it first.',
  PostedOnce: 'This was already posted to the books.',
  OneUsePerApproval: 'That approval was already used. Ask for a new one.',
  TakenBackOnce: BACK, ReversedOnce: BACK, CancelledOnce: BACK, OwnKey: PLACE, OneKey: PLACE,
};

const ruleOf = (message) => RULE.exec(message ?? '')?.[1];

/** The refusal in words, or null when the message is about something else. */
export function takenWords(message) {
  const rule = ruleOf(message);
  return rule ? RULES[rule] ?? RACES[rule] ?? PLACE : null;
}

/** Whether the command may fit in after all when it reads again. A name or code somebody typed stays taken. */
export const mayFitIn = (message) => {
  const rule = ruleOf(message);
  return Boolean(rule) && !Object.hasOwn(RULES, rule);
};
