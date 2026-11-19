#!/usr/bin/env node
// T634's faulty controls: check.mjs's judgement over a commit (default
// HEAD) passes as recorded and refuses each fault, laid in memory on the
// same inputs, with exactly the refusals named for it.
//
//   node evidence/task-634/controls.mjs [--commit <tree-ish>]
//
// - `other-file`: the commit with another file changed (README.md's blob
//   replaced).
// - `after-destroy`: the commit's test with the ClearPreview() call placed
//   after DestroyImmediate, inside the same block.
// - `neo-changed`: the commit with a change in samples/HelloWorld/neo
//   (Root.neo's blob replaced).
import { parseArgs } from 'node:util';
import { blobId } from '../task-625/replay.mjs';
import { load, verify } from './check.mjs';

const { values } = parseArgs({
  options: { commit: { type: 'string', default: 'HEAD' } },
});
const inputs = load(values.commit);
const { record } = inputs;
const OTHER = '0000000000000000000000000000000000000634';

/** The inputs with `path`'s blob replaced by `oid`. */
const replaced = (path, oid) => {
  const commit = new Map(inputs.commit);
  commit.set(path, { ...commit.get(path), oid });
  return { ...inputs, commit };
};

/** The inputs with `path`'s text in the commit replaced by `text`. */
const holding = (path, text) => {
  const bytes = Buffer.from(text, 'utf8');
  const oid = blobId(bytes);
  return {
    ...replaced(path, oid),
    read: (wanted) => (wanted === oid ? bytes : inputs.read(wanted)),
  };
};

const test = inputs.read(inputs.commit.get(record.path).oid).toString('utf8');
const { first, then } = record.order;
const pair = (a, b) => `${a}\n                ${b}`;
if (!test.includes(pair(first, then)))
  throw new Error(`the commit's ${record.path} lacks the recorded pair`);

const CONTROLS = {
  'other-file': {
    inputs: () => replaced('README.md', OTHER),
    refusals: [
      /^README\.md changed outside samples\/HelloWorld\/Assets\/Tests\/PlayMode\/NeoTileGridAuthoringBindingIntegrationTests\.cs and evidence\/task-634$/,
    ],
  },
  'after-destroy': {
    inputs: () =>
      holding(record.path, test.replace(pair(first, then), pair(then, first))),
    refusals: [
      /^samples\/HelloWorld\/Assets\/Tests\/PlayMode\/NeoTileGridAuthoringBindingIntegrationTests\.cs is not the base's with the record laid$/,
      /^TearDown calls root\.GetComponent<NeoTileGridAuthoringBinding>\(\)\?\.ClearPreview\(\); after UnityEngine\.Object\.DestroyImmediate\(root\);$/,
    ],
  },
  'neo-changed': {
    inputs: () => replaced(`${record.base.neo.path}/Root.neo`, OTHER),
    refusals: [
      /^samples\/HelloWorld\/neo\/Root\.neo changed outside samples\/HelloWorld\/Assets\/Tests\/PlayMode\/NeoTileGridAuthoringBindingIntegrationTests\.cs and evidence\/task-634$/,
      /^the samples\/HelloWorld\/neo tree is [0-9a-f]{40}, not 736675ea6d0816824d6f4837562683928da53e19$/,
    ],
  },
};

const recorded = verify(inputs);
console.log(
  `recorded:      passes (${recorded.changed.length} paths changed, ${record.base.neo.path} tree ${recorded.neo})`,
);
let failed = false;
for (const [name, control] of Object.entries(CONTROLS)) {
  let refusals = [];
  try {
    verify(control.inputs());
  } catch (error) {
    refusals = error.message.split('\n');
  }
  const matches =
    refusals.length === control.refusals.length &&
    refusals.every((refusal, at) => control.refusals[at].test(refusal));
  if (!matches) failed = true;
  console.log(
    `${`${name}:`.padEnd(14)} ${
      refusals.length === 0 ? 'PASSED (expected a refusal)' : 'refused'
    }${matches ? '' : ' (NOT the named refusals)'}: ${refusals.join('\n' + ' '.repeat(15))}`,
  );
}
if (failed) process.exitCode = 1;
