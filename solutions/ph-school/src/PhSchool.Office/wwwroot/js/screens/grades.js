import { h } from '../dom.js';

// Term grades, locking a term, the report card and awards go here once the server has them.
export const gradesPlace = () => h('section.gap', { id: 'grades' }, h('h3', null, 'Term grades'),
  h('p.hint', null, 'Working out the term grade, locking a term and the report card come in the next version. They will use the scores typed here, so nothing has to be typed again.'));
