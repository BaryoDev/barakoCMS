// A package that makes a server show how it reads rules: each type refuses with a template as its message, or passes and
// fails by one comparison. Replayed on LocalStore and on a real server by tools/compare-with-server.mjs --probes.

const DATA = {
  A: '10.10', B: 'Ana Reyes', C: 3, D: 0.1, E: true, G: '', H: '2026-12-24', N: -7.5, Quote: 'it is', Spaced: '  x  ',
  Lines: [
    { Sku: 'A1', Qty: 2, Price: 10.5, Kind: 'Meal', Tags: ['hot', 'new'] },
    { Sku: 'B2', Qty: 1, Price: 99.99, Kind: 'Room', Tags: [] },
    { Sku: 'C3', Qty: 0.125, Price: 8, Kind: 'meal' },
  ],
  Map: { Red: 5, Blue: { Deep: 7 } }, Words: ['one', 'two', 'three'], Empty: [],
};

const TEMPLATES = [
  '{{A}}|{{B}}|{{C}}|{{D}}|{{E}}|{{G}}|{{H}}|{{N}}|{{Missing}}', '{{ a }} {{  B  }}', '{{Lines}}', '{{Map}}', '{{Empty}}', '{{Words}}',
  '{{Lines.Sku}}', '{{Lines[0].Price}}', '{{Lines[last].Sku}}', '{{Lines[9].Sku}}', '{{Lines[Kind=meal].Sku}}', '{{Lines[Sku=B2].Price}}', '{{lines[sku=b2].price}}',
  '{{Words[1]}}', '{{Words[last]}}', '{{Map.Red}}', '{{Map.Blue.Deep}}', '{{map.blue.deep}}', '{{Map.$keys}}', '{{Lines[0].Tags[1]}}', '{{Lines.Tags}}', '{{B.Deep}}', '{{Lines.Missing}}',
  '{{= A + C }}', '{{= A * C }}', '{{= A - 10.1 }}', '{{= 10.1 - 10.1 }}', '{{= C / 3 }}', '{{= 1 / 3 }}', '{{= 2 / 3 }}', '{{= -C }}', '{{= - ( C + 2 ) * 3 }}', '{{= 2 + 3 * 4 }}', '{{= (2 + 3) * 4 }}',
  '{{= round(2.5) }}', '{{= round(-2.5) }}', '{{= round(2.345, 2) }}', '{{= round(2, 2) }}', '{{= round(2.5, 29) }}', '{{= round(2.5, -1) }}', '{{= round(2.5, 1.5) }}', '{{= round(1, 2, 3) }}',
  '{{= min(C, 2, A) }}', '{{= max(C, 2, A) }}', '{{= sum(Lines.Price) }}', '{{= sum(Lines.Qty) * 2 }}', '{{= sum(Words) }}', '{{= sum(Empty) }}', '{{= sum(Missing) }}', '{{= SUM( Lines.Qty ) }}',
  "{{= ifeq(B, 'ana reyes', 'yes', 'no') }}", '{{= ifeq(C, 3, A, D) }}', "{{= ifeq(C, '3.0', 1, 2) }}", '{{= ifeq(C, 3, 1) }}', "{{= 'text' }}", "{{= 'a' + 1 }}", '{{= B * 2 }}', '{{= Missing + 1 }}', '{{= G * 5 }}',
  '{{= C / 0 }}', '{{= C / G }}', '{{= C + }}', '{{= (C }}', '{{= C ) }}', '{{= nothing(C) }}', '{{= 1.2.3 }}', '{{= 1 2 }}', "{{= 'open }}", '{{= }}', '{{= C & 2 }}', '{{= .5 }}', '{{= 5. }}',
  '{{= 79228162514264337593543950335 + 1 }}', '{{= 79228162514264337593543950335 * 10 }}', '{{= 0.0000000000000000000000000001 / 10 }}', '{{= 100 / 8 }}', '{{= 1.10 * 1.10 }}', '{{= 1000000 * 0.000001 }}', '{{= E + 1 }}', '{{= Lines[0].Qty * Lines[0].Price }}',
  '$TODAY', '$TODAY+1d', '$TODAY-1mo', '$TODAY+1y', '$TODAY+36h', 'a $TODAY-2d b', '{{B}} by $CURRENT_USER', '$TODAY+1w', '{{let.sum}} {{let.count}} {{let.word}} {{let.none}}', '{{= let.sum - 1 }}', '{{let.sum}}{{LET.SUM}}', '{{parent.B}}', '}} {{', '{{}}',
];

const VALUES = ['', '0', '-0', '0.0', '1', '1.0', '01', '10', '9', '-1', '+1', '.5', '5.', '1,000', '1e3', ' 1', 'a', 'A', 'b', 'abc', 'a,b', 'true', 'True', '2026-12-24', '2026-12-24T00:00:00Z', '2026-12-24T08:00:00+08:00', '2026-12-23', '2026-02-30', 'null', '-', '_', 'Z', '99999999999999999999999999999999'];
const OPS = ['eq', 'ne', 'gt', 'gte', 'lt', 'lte', 'in', 'empty', 'notEmpty'];

const field = (name, type) => ({ name, displayName: name, type });
const SHAPE = [['A', 'string'], ['B', 'string'], ['C', 'int'], ['D', 'decimal'], ['E', 'bool'], ['G', 'string'], ['H', 'string'], ['N', 'decimal'], ['Quote', 'string'], ['Spaced', 'string'], ['Lines', 'json'], ['Map', 'json'], ['Words', 'json'], ['Empty', 'json']];

export function probePackage() {
  const contentTypes = {};
  TEMPLATES.forEach((message, index) => {
    contentTypes[`say${index}`] = {
      displayName: `Say ${index}`, fields: SHAPE.map(([name, type]) => field(name, type)),
      rules: [{
        name: 'says', when: 'Save', message, timeZone: 'Asia/Manila',
        let: [{ kind: 'value', value: '{{= sum(Lines.Qty) }}', as: 'sum' }, { kind: 'count', contentType: 'say0', as: 'count' }, { kind: 'field', field: 'Words[0]', as: 'word' }],
        all: [{ kind: 'field', field: 'B', op: 'empty', value: '' }],
      }],
    };
  });
  for (const op of OPS) {
    contentTypes[`op${op}`] = {
      displayName: op, fields: [field('Left', 'string'), field('Right', 'string')],
      rules: [{ name: 'compares', when: 'Save', message: 'No.', all: [{ kind: 'field', field: 'Left', op, value: '{{Right}}' }] }],
    };
  }
  const grant = { create: { enabled: true }, read: { enabled: true } };
  return {
    version: 1,
    package: { name: 'rule-probes', version: '0.1.0', title: 'Rule probes', requires: { core: '>=5.0.0' } },
    contentTypes,
    roles: { Owner: { description: 'Does everything', systemCapabilities: [] } },
    permissionRules: Object.fromEntries(Object.keys(contentTypes).map((name) => [`Owner/${name}`, grant])),
  };
}

/** Every template, and one comparison in so many. */
export function* probeSequence(oneIn = 1) {
  let comparison = 0;
  const make = (contentType, data) => ({ op: 'create', contentType, id: crypto.randomUUID(), data });
  for (const [index, template] of TEMPLATES.entries()) yield { name: template, steps: [make(`say${index}`, DATA)] };
  for (const op of OPS) {
    for (const Left of VALUES) {
      if (op === 'empty' || op === 'notEmpty') yield { name: `${op} '${Left}'`, steps: [make(`op${op}`, { Left, Right: '' })] };
      else for (const Right of VALUES) if (comparison++ % oneIn === 0) yield { name: `'${Left}' ${op} '${Right}'`, steps: [make(`op${op}`, { Left, Right })] };
    }
  }
}
