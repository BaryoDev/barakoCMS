import { html, Columns, Row, Stack, TextInput } from '../../../shell/kit.mjs';
import { useNarrow } from './common.mjs';

/** The search box always in reach; on a phone the rest of the choices fold away under a line that says what is chosen. */
export function Filters({ find, setFind, chosen, children, tools }) {
  const narrow = useNarrow();
  const choices = html`<${Columns} min=${170}>${children}<//>`;
  return html`<${Stack} tight>
    <${Row}><div style=${{ flex: '1 1 260px', maxWidth: narrow ? 'none' : '460px' }}><${TextInput} label="Search" hideLabel value=${find} onValue=${setFind} placeholder="Scan, or type a name or code" /></div>${!narrow && tools}<//>
    ${narrow ? html`<details><summary>${chosen}</summary><${Stack} tight>${choices}<${Row}>${tools}<//><//></details>` : choices}
  <//>`;
}
