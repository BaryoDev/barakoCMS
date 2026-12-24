import { html, Dialog, SearchPicker, Loading, Stack, Button, useLoad, useState } from '../../../shell/kit.mjs';
import { flat, stayText, NO_NUMBER } from './common.mjs';

/** Finds the booking that gets the room picked on the calendar. The bill then asks the rest. */
export function AddToBooking({ store, picked, onChoose, onClose }) {
  const [id, setId] = useState('');
  const read = useLoad(async () => (await Promise.all(['InHouse', 'Reserved'].map((state) => store.list('booking', { state })))).flat().map(flat), [store]);
  return html`<${Dialog} open title=${`Add room ${picked.room.code} to a booking`} size="small" onClose=${onClose}
    footer=${html`<${Button} onClick=${onClose}>Go back<//><${Button} main disabled=${!id} onClick=${() => onChoose(id)}>Go on<//>`}><${Loading} of=${read}>${() => {
      const options = read.value.map((b) => ({ id: b.id, title: b.GuestName || b.Number, sub: `${b.Number || NO_NUMBER}, ${stayText(b.Arrival, b.Departure)}${b.EventName ? `, ${b.EventName}` : ''}` }));
      return html`<${Stack}><p>${stayText(picked.from, picked.to)}</p>
        <${SearchPicker} label="Which booking?" placeholder="Type a name or booking number" value=${id} onValue=${setId} options=${options} /><//>`;
    }}<//><//>`;
}
