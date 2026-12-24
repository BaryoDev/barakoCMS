// What a person typed and has not saved. Leaving a screen, or the page, asks first while there is any.
const open = new Map();

export const changed = (name, question = 'You have typed something that is not saved. Leave it?') => open.set(name, question);
export const settled = name => open.delete(name);
export const forgetAll = () => open.clear();
export const hasUnsaved = () => open.size > 0;

export const mayLeave = () => !hasUnsaved() || window.confirm([...open.values()].at(-1));

window.addEventListener('beforeunload', e => { if (hasUnsaved()) e.preventDefault(); });
