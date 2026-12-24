import { get } from './api.js';

const TEACHER = '7b1f0c10-52a4-4c0e-9d0a-5c4001000003';

// What the server says this person may do. It asks again at every request; here it only decides what is shown.
export async function whoAmI() {
  const [me, school, types] = await Promise.all([get('/api/me'), get('/api/schools/me'), get('/api/contents/types')]);
  const can = new Set([...me.capabilities, ...school.capabilities]);
  const [readable, creates, changes] = [types.items.map(t => t.name), school.mayCreate, school.mayUpdate].map(names => new Set(names));
  return {
    ...me,
    isTeacher: me.roles.some(r => r.id === TEACHER),
    can: capability => can.has('*') || can.has(capability),
    reads: type => readable.has(type),
    creates: type => creates.has(type),
    changes: type => changes.has(type),
    roleNames: me.roles.map(r => r.name.replace(/^School /, '')).join(', '),
  };
}
