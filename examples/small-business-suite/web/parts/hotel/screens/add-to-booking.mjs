import { html, Dialog, SearchPicker, Loading, Stack, Button, useLoad, useState } from '../../../shell/kit.mjs';
import { stayText } from './common.mjs';
import { openBookings } from './open-bookings.mjs';

/** Finds the booking that gets the room picked on the calendar. The bill then asks the rest. */
export function AddToBooking({ store, today, picked, onChoose, onClose }) {
  const [id, setId] = useState('');
  const read = useLoad(() => openBookings(store, today), [store, today]);
  return html`<${Dialog} open title=${`Add room ${picked.room.code} to a booking`} size="small" onClose=${onClose}
    footer=${html`<${Button} onClick=${onClose}>Go back<//><${Button} main disabled=${!id} onClick=${() => onChoose(id)}>Go on<//>`}>
      <${Loading} of=${read}>${() => html`<${Stack}><p>${stayText(picked.from, picked.to)}</p>
        <${SearchPicker} label="Which booking?" placeholder="Type a name or booking number" value=${id} onValue=${setId} options=${read.value} /><//>`}<//>
    <//>`;
}
