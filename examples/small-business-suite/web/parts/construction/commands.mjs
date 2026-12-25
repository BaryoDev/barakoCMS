// The commands of construction. Each is (store, input, ctx) => { steps, key, result }; web/engine/run.mjs submits the steps.
import * as billing from './commands/billing.mjs';
import * as costs from './commands/costs.mjs';
import * as posting from './commands/post-day.mjs';
import { onDrawer } from '../shared/turns.mjs';

export const [collect, giveBack, cancelEntry] = [billing.collect, billing.giveBack, billing.cancelEntry].map(onDrawer);
export const [addCost, addLabourDay, reverseCost] = [costs.addCost, costs.addLabourDay, costs.reverseCost].map(onDrawer);
export { addWorker, saveUnitCost, setDayRate } from './commands/unit-costs.mjs';
export { acceptEstimate, addItems, copyItems, createEstimate, declineEstimate, dropEstimate, removeItem, reviseEstimate, sendEstimate } from './commands/estimates.mjs';
export { closeProject, completeProject, createProject, loseProject, reopenProject, resumeProject } from './commands/projects.mjs';
export { billAdvance, billProgress, releaseRetention } from './commands/billing.mjs';
export { costRoom, mayReverse, nameSupplier } from './commands/costs.mjs';
export const postDay = onDrawer(posting.postDay);
