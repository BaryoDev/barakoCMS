import { Refused, get, newId, post } from '../api.js';
import { button, done, fill, h, message, top } from '../dom.js';
import { form } from '../form.js';
import { leave } from '../signin.js';
import { count } from '../words.js';

const SETUP = '/api/schools/setup';
const START = 'default';

// Null when no school has this short name. Only admin gets that far, since nobody else can sign in to it.
export async function schoolName(tenant) {
  try {
    return (await get(`/api/tenants/${encodeURIComponent(tenant)}/public`))?.name ?? tenant;
  } catch (problem) {
    if (problem instanceof Refused && problem.status === 404) return null;
    throw problem;
  }
}

export const isMissing = (me, name) => me.can('set_up_school') && (name === null || !me.reads('school-year'));

// What admin sees after signing in with a short name that no school has yet, or whose school has no records yet.
export function newSchoolPage(tenant, name) {
  const away = h('p.space-above', null, button('Go back and type another short name', leave, { id: 'another-school' }));
  if (tenant === START) return [top('Which school?'), h('p.note', null, 'Go back and type the short name of your school. For a new school, type the short name you want for it, such as kunwari-school.'), away];
  const prepare = async key => { await post(SETUP, {}, key); return () => location.reload(); };
  if (name) return [top(`${name} is not ready yet`, 'Its records are made once, before the first person starts.'), form({ fields: [], action: 'Make it ready', save: (values, key) => prepare(key) }), away];
  return [
    top(`There is no school called ${tenant} yet`, 'When you mistyped it, go back. When it is a new school, make it here.'),
    form({
      fields: [{ name: 'name', label: 'Full name of the school', required: true, max: 200, hint: `Its short name will be ${tenant}. Everybody types that to sign in, and it cannot be changed.` }],
      action: 'Make this school',
      async save(values, key) { await post('/api/tenants', { handle: tenant, name: values.name }, key); return prepare(newId()); },
    }), away];
}

// A new version can need more kinds of records. Pressing this when nothing is missing changes nothing.
export function afterUpdate() {
  const news = h('div.space-above', { id: 'updated' });
  const go = button('Add what this version needs', async () => {
    go.disabled = true;
    try {
      const { created, fieldsAdded, leftAsIs } = await post(SETUP, {}, newId());
      const added = created.length + fieldsAdded.length;
      fill(news, done(added ? `${count(added, 'addition')} made. Nothing that was there is changed.` : 'Nothing was missing.', leftAsIs.length > 0 && `Not the same as in this version, and left alone: ${leftAsIs.join(', ')}. Tell whoever looks after the system.`));
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      fill(news, message('Nothing is added', problem.reasons.map(r => r.text)));
    }
    go.disabled = false;
    news.firstChild.focus();
  }, { id: 'after-update' });
  return h('section.space-above', null, h('h3', null, 'After an update'), h('p.space-below', null, 'Press this once after a new version of this system was put in.'), go, news);
}
