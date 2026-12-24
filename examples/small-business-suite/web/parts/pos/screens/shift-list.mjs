import { html } from '../../../shell/kit.mjs';
import { ShiftList } from '../../hotel/screens/report-shifts.mjs';

/** The shifts are one list for every kind of business; only the screen of one shift differs. */
export function TillShifts(props) {
  const open = (to, params) => props.navigate(to === 'hotel-shift' ? 'pos-shift' : to, params);
  return html`<${ShiftList} ...${props} navigate=${open} />`;
}
