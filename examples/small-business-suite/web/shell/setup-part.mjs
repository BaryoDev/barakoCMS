import { registerPart } from './registry.mjs';
import { DeviceScreen } from './device-screen.mjs';

registerPart({
  id: 'setup',
  screens: [{ id: 'device', title: 'This device', component: DeviceScreen, order: 80 }],
});
