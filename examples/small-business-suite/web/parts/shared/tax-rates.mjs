// The rates in force on a day. Each setting counts from EffectiveFrom until the day before ReplacedOn, which is the EffectiveFrom of the next one and
// is empty on the last. The server refuses a line that names a setting which is not in force on its day, so a new setting has to end the one before.

export const inForce = (setting, day) => setting.EffectiveFrom <= day && !(setting.ReplacedOn && setting.ReplacedOn <= day);

/** The setting of a day, or null. When a list from before ReplacedOn has more than one, the latest counts. */
export const rateOf = (settings, day) => settings.filter((setting) => inForce(setting, day)).sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1))[0] ?? null;

const blank = (value) => value === undefined || value === null || value === '';
// Ended is worked out by the server and cannot be sent.
const given = ({ Ended, ...data }) => Object.fromEntries(Object.entries(data).filter(([, value]) => !blank(value)));

/**
 * Saves a setting, a new one when entry is null, and ends each setting on the day the next one starts. Only one setting may be without an end, so the
 * others are ended first; when the setting itself is then refused, they are put back.
 */
export async function saveTaxRates(store, { entry = null, data, id = crypto.randomUUID() }) {
  const settings = await store.list('taxSetting');
  const own = { ...entry?.data, ...data };
  const others = settings.filter((setting) => setting.id !== entry?.id);
  const days = [...others.map((setting) => setting.data.EffectiveFrom), own.EffectiveFrom].sort();
  const endOf = (day) => days[days.indexOf(day) + 1] ?? null;
  const change = async (setting, ReplacedOn) => store.update(setting.id, given({ ...setting.data, ReplacedOn }), {});
  const wrong = others.filter((setting) => (setting.data.ReplacedOn ?? null) !== endOf(setting.data.EffectiveFrom));
  const [ended, last] = [wrong.filter((setting) => endOf(setting.data.EffectiveFrom)), wrong.filter((setting) => !endOf(setting.data.EffectiveFrom))];

  const done = [];
  try {
    for (const setting of ended) { await change(setting, endOf(setting.data.EffectiveFrom)); done.unshift(setting); }
    const kept = given({ ...own, ReplacedOn: endOf(own.EffectiveFrom) });
    if (entry) await store.update(entry.id, kept, entry.version === undefined ? {} : { version: entry.version });
    else await store.batch([{ op: 'create', contentType: 'taxSetting', id, data: kept }], { key: crypto.randomUUID() });
  } catch (error) {
    for (const setting of done) await change(setting, setting.data.ReplacedOn);
    throw error;
  }
  for (const setting of last) await change(setting, null);
  return entry?.id ?? id;
}
