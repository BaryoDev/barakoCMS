import { registerPart } from './registry.mjs';
import { DeviceScreen } from './device-screen.mjs';
import { Gallery } from './gallery.mjs';

registerPart({
  id: 'setup',
  screens: [
    { id: 'device', title: 'This device', component: DeviceScreen, order: 80 },
    { id: 'gallery', title: 'Building blocks', roles: ['Owner'], component: Gallery, order: 99 },
  ],
});
