// The sample businesses offered by the practice copy. Each is built on an empty store the first time it is opened.
const inTurn = (load, name) => async (store, { today, users }) => (await load())[name](store, { today, users });

export const businesses = [
  { id: 'hotel', name: 'Sampaguita Street Inn', place: 'Hotel, Tagbilaran City', parts: ['hotel', 'pos', 'books'], seed: inTurn(() => import('./hotel.mjs'), 'buildHotel') },
  { id: 'shop', name: 'Aling Nena General Store', place: 'Neighbourhood store, Loboc', parts: ['pos', 'inventory', 'books'], seed: inTurn(() => import('./shop.mjs'), 'buildShop') },
  { id: 'construction', name: 'Kalachuchi Builders', place: 'Construction, Tagbilaran City', parts: ['construction', 'inventory', 'books'], seed: inTurn(() => import('./construction.mjs'), 'buildConstruction') },
];
