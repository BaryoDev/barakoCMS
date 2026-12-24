// Brings the package on a server to a newer edition. A package install never changes the steps (lifecycle) or the
// uniqueness rules of a type that exists or who may read a field of it, and refuses a new required field while there
// are entries. So those are changed first, each by its own request, and put back when the install is then refused.
//
// Everything is tried without saving before anything is changed: what would stand in the way stops the upgrade there.

export class UpgradeStopped extends Error {}

const PATIENCE = { times: 150, ms: 2000 };
/** The server works through the entries of a changed field and takes nothing else for that type meanwhile, and it takes so many requests a minute. */
const patient = (server) => ({
  async call(...request) {
    for (let left = PATIENCE.times; ; left--) {
      try {
        return await server.call(...request);
      } catch (error) {
        if (left === 0 || !/field change running|with 429/i.test(error.message)) throw error;
        await new Promise((resolve) => { setTimeout(resolve, PATIENCE.ms); });
      }
    }
  },
});

const same = (a, b) => a.toLowerCase() === b.toLowerCase();
const named = (list, name) => list.find((one) => same(one.name, name));
/** The server gives every part of a transition, and a package leaves out what is empty. */
const plainLifecycle = ({ states, initialState, transitions }) => ({
  states, initialState, transitions: transitions.map(({ name, from, to, requiredFields, optionalFields }) => ({ name, from, to, requiredFields: requiredFields ?? [], optionalFields: optionalFields ?? [] })),
});
const isSame = (a, b) => JSON.stringify(plainLifecycle(a)) === JSON.stringify(plainLifecycle(b));

async function typesOf(server) {
  const types = [];
  for (let page = 1, more = true; more; page++) {
    const answer = await server.call('GET', `/api/content-types?page=${page}&pageSize=100`);
    types.push(...answer.items);
    more = answer.hasNextPage;
  }
  return types;
}

const LEVELS = ['Public', 'Members', 'Sensitive', 'Hidden'];
const readersOf = ({ sensitivity = 'Public', visibleToRoles = [], mask = 'Default' }) => ({ sensitivity, visibleToRoles: [...visibleToRoles ?? []].sort(), mask });
const plainRules = (rules) => (rules ?? []).map(({ name, fields, whenState }) => ({ name, fields, ...(whenState && { whenState }) }));

const EARLIER = 'Earlier entry';
/** Key holds an entry's own id, for the rules to find it by. Entries from before it was required do not have it. */
const needsOwnIds = (field, stored) => Boolean(field?.isRequired && !(stored?.isRequired && stored.defaultValue !== EARLIER));

/** What an install would refuse, for each type: the new lifecycle and uniqueness rules, and the new fields that are needed for them or required. */
export function typeChanges(packageDocument, types) {
  const changes = [];
  for (const [name, { lifecycle, uniqueness, fields }] of Object.entries(packageDocument.contentTypes)) {
    const stored = named(types, name);
    if (!stored) continue;
    const moves = lifecycle && !(stored.lifecycle && isSame(stored.lifecycle, lifecycle)) ? plainLifecycle(lifecycle) : null;
    const rules = JSON.stringify(plainRules(uniqueness)) === JSON.stringify(plainRules(stored.uniqueness)) ? null : plainRules(uniqueness);
    const used = new Set([...(moves?.transitions ?? []).flatMap((move) => [...move.requiredFields, ...move.optionalFields]), ...(rules ?? []).flatMap((rule) => rule.fields)]);
    const missing = fields.filter((field) => (used.has(field.name) || field.isRequired) && !named(stored.fields, field.name));
    const readers = fields.map((field) => ({ name: field.name, now: readersOf(field), before: named(stored.fields, field.name) }))
      .filter(({ now, before }) => before && JSON.stringify(now) !== JSON.stringify(readersOf(before)));
    const ownIds = needsOwnIds(named(fields, 'Key'), named(stored.fields, 'Key'));
    if (moves || rules || ownIds || missing.length + readers.length > 0) changes.push({ name, stored, lifecycle: moves, uniqueness: rules, readers, missing, ownIds });
  }
  return changes;
}

// The server takes a new required field on a type with entries only with a value for them. The new edition then takes that default away again.
const forEarlier = (field) => (field.isRequired && field.defaultValue === undefined && ['string', 'text'].includes(field.type) ? { ...field, defaultValue: EARLIER } : field);
const addField = (server, name, field, dryRun) => {
  const { name: fieldName, ...rest } = forEarlier(field);
  return server.call('POST', `/api/content-types/${name}/fields`, { ...rest, fieldName, dryRun });
};
const setUniqueness = (server, name, uniqueness) => server.call('PUT', `/api/content-types/${name}/uniqueness`, { uniqueness });
const setLifecycle = (server, name, lifecycle, version) => server.call('PUT', `/api/content-types/${name}/lifecycle`, { lifecycle, dryRun: false }, { 'If-Match': `"${version}"` });

const setReaders = (server, name, field, readers) => server.call('PUT', `/api/content-types/${name}/fields/${field}/sensitivity`, readers);

/** What the server says would stand in the way. Fields that are still to be added are left out of the question. */
async function obstacles(server, { name, lifecycle, readers, missing }) {
  const shown = readers.filter(({ now, before }) => LEVELS.indexOf(now.sensitivity) < LEVELS.indexOf(before.sensitivity));
  if (shown.length > 0) return shown.map((field) => `${name}: the new edition shows ${field.name} to more people than now. Decide that in the console of the server first.`);
  for (const field of missing) await addField(server, name, field, true);
  if (!lifecycle) return [];
  const isMissing = (field) => missing.some((one) => same(one.name, field));
  const asked = { ...lifecycle, transitions: lifecycle.transitions.map((move) => ({ ...move, requiredFields: move.requiredFields.filter((field) => !isMissing(field)), optionalFields: move.optionalFields.filter((field) => !isMissing(field)) })) };
  const { blockers = [] } = await server.call('PUT', `/api/content-types/${name}/lifecycle`, { lifecycle: asked, dryRun: true });
  return blockers.map(({ message }) => `${name}: ${message}`);
}

const versionOf = async (server, name) => named(await typesOf(server), name).version;

/** The rules of a type, set through a configuration document of that type alone. */
async function setRules(server, name, rules) {
  const { contentTypes, version } = await server.call('GET', `/api/config/export?sections=contentTypes&types=${name}`);
  const [[key, type]] = Object.entries(contentTypes);
  await server.call('POST', '/api/config/apply', { document: { version, contentTypes: { [key]: { ...type, rules } } } });
}

async function withoutRules(server, { name, stored }, work) {
  await setRules(server, name, []);
  try {
    return await work();
  } finally {
    await setRules(server, name, stored.rules);
  }
}

/** Writes the own id into every entry that can still change. The rules that forbid an edit are off meanwhile, so nobody else may be working. */
async function fillOwnIds(server, { name, stored }, lifecycle) {
  const canMove = new Set(lifecycle.transitions.map((move) => move.from));
  const pageOf = (page) => server.call('GET', `/api/contents?${new URLSearchParams({ contentType: stored.name, pageSize: 100, page })}`);
  const first = await pageOf(1);
  const pages = [first];
  for (let page = 2; page <= first.totalPages; page++) pages.push(await pageOf(page));
  const entries = pages.flatMap(({ items }) => items).filter((entry) => canMove.has(entry.lifecycleState) && entry.data.Key !== entry.id);
  const computed = new Set(stored.fields.filter((field) => field.computed || field.rollup).map((field) => field.name));
  const own = ({ id, data, version }) => ({ data: { ...Object.fromEntries(Object.entries(data).filter(([field]) => !computed.has(field))), Key: id }, version });
  for (let from = 0; from < entries.length; from += 8) await Promise.all(entries.slice(from, from + 8).map((entry) => server.call('PUT', `/api/contents/${entry.id}`, own(entry))));
  return entries.length;
}

/** Changes the types one after the other. Answers what undoes it. */
async function applyChanges(server, changes, tell) {
  const done = [];
  const undo = async () => {
    for (const { name, stored, step, field } of [...done].reverse()) {
      if (step === 'readers') await setReaders(server, name, field.name, { ...readersOf(field.before), acknowledgeDisclosure: true });
      else if (step === 'uniqueness') await setUniqueness(server, name, plainRules(stored.uniqueness));
      else await setLifecycle(server, name, plainLifecycle(stored.lifecycle), await versionOf(server, name));
    }
  };
  try {
    for (const change of changes) {
      const { name, stored, lifecycle, uniqueness, readers, missing, ownIds } = change;
      for (const field of missing) await addField(server, name, field, false);
      if (ownIds) {
        const count = await withoutRules(server, change, () => fillOwnIds(server, change, lifecycle ?? stored.lifecycle));
        if (count > 0) tell(`${stored.displayName}: ${count} earlier entries prepared for the new rules`);
      }
      if (lifecycle) {
        await setLifecycle(server, name, lifecycle, await versionOf(server, name));
        done.push({ name, stored, step: 'lifecycle' });
      }
      if (uniqueness) {
        await setUniqueness(server, name, uniqueness);
        done.push({ name, stored, step: 'uniqueness' });
      }
      for (const field of readers) {
        await setReaders(server, name, field.name, field.now);
        done.push({ name, stored, step: 'readers', field });
      }
      tell(`The new rules for ${stored.displayName}`);
    }
  } catch (error) {
    await undoOrSay(undo, error);
  }
  return undo;
}

async function undoOrSay(undo, cause) {
  try {
    await undo();
  } catch (error) {
    throw new UpgradeStopped(`${cause.message} What was changed before could not be put back (${error.message}). Restore the backup before anybody works on.`);
  }
  throw new UpgradeStopped(`${cause.message} What was changed before that was put back. Go back to the earlier edition of this folder and start it, then everybody can work on.`);
}

const keyOf = (item) => `${item.section}/${item.key}`;

/** plan is the server's answer to the package as it stands. */
export async function upgradePackage(connection, packageDocument, plan, { replace = false, tell = () => {} } = {}) {
  const server = patient(connection);
  const planOf = (resolutions) => server.call('POST', '/api/config/packages/plan', { document: packageDocument, ...(resolutions && { resolutions }) });
  const own = plan.upgrade.items.filter((item) => item.needsResolution);
  if (own.length > 0 && !replace) throw new UpgradeStopped(`These were changed on this server by hand, or by an upgrade that stopped halfway: ${own.map((item) => item.key).join(', ')}. To put the new edition in their place, add --replace. Nothing was changed.`);
  const changes = typeChanges(packageDocument, await typesOf(server));
  const inTheWay = (await Promise.all(changes.map((change) => obstacles(server, change)))).flat();
  if (inTheWay.length > 0) throw new UpgradeStopped(`${inTheWay.join(' ')} Nothing was changed.`);

  const undo = await applyChanges(server, changes, tell);
  try {
    // Nothing had been changed by hand before, so what the server now calls changed is what was done above, and the new edition wins.
    let ready = changes.length > 0 ? await planOf() : plan;
    const ours = ready.upgrade.items.filter((item) => item.needsResolution);
    const resolutions = Object.fromEntries(ours.map((item) => [keyOf(item), 'overwrite']));
    if (ours.length > 0) ready = await planOf(resolutions);
    await server.call('POST', '/api/config/packages/install', {
      document: packageDocument, expectHash: ready.package.hash, upgrade: { expectPlan: ready.upgrade.token, allowDestructive: false, ...(ours.length > 0 && { resolutions }) },
    });
  } catch (error) {
    await undoOrSay(undo, error);
  }
}
