import { registerPart } from '../../shell/registry.mjs';
import { BUILDERS, OFFICE } from './screens/common.mjs';
import { BillScreen } from './screens/bill.mjs';
import { CostsScreen } from './screens/costs.mjs';
import { EstimateScreen } from './screens/estimate.mjs';
import { ProjectScreen } from './screens/project.mjs';
import { ProjectsScreen } from './screens/projects.mjs';
import { BudgetReport, CostsReport, LabourReport, ProjectsReport, ReceivablesReport } from './screens/reports.mjs';
import { UnitCostScreen, UnitCostsScreen } from './screens/unit-costs.mjs';
import { UnnamedScreen } from './screens/unnamed.mjs';
import { WorkersScreen } from './screens/workers.mjs';

registerPart({
  id: 'construction',
  screens: [
    { id: 'projects', title: 'Projects', roles: BUILDERS, component: ProjectsScreen, order: 10 },
    { id: 'costs', title: 'Post costs', roles: BUILDERS, component: CostsScreen, order: 20 },
    { id: 'bill', title: 'Bill the work done', roles: OFFICE, component: BillScreen, order: 30 },
    { id: 'unit-costs', title: 'Unit costs', roles: BUILDERS, component: UnitCostsScreen, order: 40 },
    { id: 'workers', title: 'Workers', roles: BUILDERS, component: WorkersScreen, order: 50 },
    { id: 'project', title: 'Project', roles: BUILDERS, component: ProjectScreen, order: 90, hidden: true },
    { id: 'estimate', title: 'Quotation', roles: BUILDERS, component: EstimateScreen, order: 91, hidden: true },
    { id: 'unit-cost', title: 'Unit cost', roles: BUILDERS, component: UnitCostScreen, order: 92, hidden: true },
    { id: 'unnamed', title: 'No supplier named', roles: OFFICE, component: UnnamedScreen, order: 93, hidden: true },
  ],
});

registerPart({
  id: 'reports',
  for: 'construction',
  screens: [
    { id: 'projects', title: 'All projects', roles: OFFICE, component: ProjectsReport, order: 50 },
    { id: 'project-budget', title: 'Budget against actual cost', roles: BUILDERS, component: BudgetReport, order: 51 },
    { id: 'project-receivables', title: 'Owed by clients', roles: OFFICE, component: ReceivablesReport, order: 52 },
    { id: 'project-costs', title: 'Project costs', roles: BUILDERS, component: CostsReport, order: 53 },
    { id: 'project-labour', title: 'Labour by worker', roles: BUILDERS, component: LabourReport, order: 54 },
  ],
});
