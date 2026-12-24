// A voucher or deposit whose shift is closed stays as it is: the signed report of that shift counts it.
import { html, Button, Notice, useLoad } from '../../../shell/kit.mjs';
import { isFinal } from '../commands.mjs';

/** Null while it is not known yet, so that no button to void it shows and goes away again. */
export const useFinal = (store, paper) => useLoad(async () => (paper ? isFinal(store, paper.shift) : null), [store, paper?.id]).value ?? null;

export function FinalPaper({ store, navigate, what }) {
  const mayWrite = store.can('create', 'periodClose');
  return html`<${Notice} title=${`The shift of this ${what} is closed`} action=${mayWrite && html`<${Button} onClick=${() => navigate('books-entry')}>Write the correction<//>`}>
    Its report is final, so the ${what} is not voided any more. ${mayWrite ? 'Correct it with a new entry dated today.' : 'The bookkeeper corrects it with a new entry.'}<//>`;
}
