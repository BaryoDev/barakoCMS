// Pricing a unit cost build-up. The package's save rules check every figure worked out here, so the two cannot drift apart.
import { CommandError } from '../../engine/errors.mjs';
import { dec } from '../../engine/decimal.mjs';

const ONE = dec(1);
const HUNDRED = dec(100);
const sum = (lines) => lines.reduce((total, line) => total.add(dec(line.Amount)), dec(0));

/** Quantity, plus the share wasted, times the rate. */
export const lineAmount = ({ Qty, Waste = 0, Rate }) => dec(Qty).mul(ONE.add(dec(Waste).div(HUNDRED))).mul(dec(Rate)).round(2);

const priced = (lines) => lines.map((line) => ({ ...line, Amount: lineAmount(line).toNumber() }));

/** Materials are for one unit of work. Labour and equipment are for `Output` units, a crew's day for example. */
export function buildUp({ Output = 1, MinorTools = 0, Materials = [], Labour = [], Equipment = [] }) {
  const output = dec(Output);
  if (output.cmp(dec(0)) <= 0) throw new CommandError('The output must be above zero.', { field: 'output' });
  const [materials, labour, equipment] = [Materials, Labour, Equipment].map(priced);
  const labourCost = sum(labour).div(output).round(2);
  const tools = labourCost.mul(dec(MinorTools)).round(2);
  return {
    Output: output.toNumber(), MinorTools: dec(MinorTools).toNumber(), Materials: materials, Labour: labour, Equipment: equipment,
    MaterialCost: sum(materials).round(2).toNumber(), LabourCost: labourCost.toNumber(),
    EquipmentCost: sum(equipment).div(output).round(2).add(tools).toNumber(),
  };
}
