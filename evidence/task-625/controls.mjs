#!/usr/bin/env node
// T625's faulty controls: replay.mjs's judgement over a commit (default
// HEAD) passes as recorded and refuses each fault, laid in memory on the
// same inputs, for its own reason.
//
//   node evidence/task-625/controls.mjs [--commit <tree-ish>]
//
// - `old-text`: an entry whose old text no longer matches the base.
// - `outside`: the commit with a change outside samples/HelloWorld/neo
//   (README.md's blob replaced).
// - `dangling-lookup`: T607's excluded entry applied as well.
import { parseArgs } from 'node:util';
import { load, verify } from './replay.mjs';

const { values } = parseArgs({
  options: { commit: { type: 'string', default: 'HEAD' } },
});
const inputs = load(values.commit);
const { record } = inputs;

const CONTROLS = {
  'old-text': {
    inputs: () => {
      const [first, ...rest] = record.entries;
      const [edit, ...edits] = first.edits;
      return {
        ...inputs,
        record: {
          ...record,
          entries: [
            { ...first, edits: [{ ...edit, old: `${edit.old};` }, ...edits] },
            ...rest,
          ],
        },
      };
    },
    refusal: /^Classes\/ExitPromptObject\.neo:14:3 lacks /,
  },
  outside: {
    inputs: () => {
      const commit = new Map(inputs.commit);
      commit.set('README.md', {
        ...commit.get('README.md'),
        oid: '0000000000000000000000000000000000000001',
      });
      return { ...inputs, commit };
    },
    refusal: /^README\.md changed outside samples\/HelloWorld\/neo$/,
  },
  'dangling-lookup': {
    inputs: () => ({
      ...inputs,
      record: {
        ...record,
        entries: [...record.entries, ...record.excluded],
      },
    }),
    refusal: /^the commit's samples\/HelloWorld\/neo differs from the record's at Root\.neo$/,
  },
};

const results = { recorded: verify(inputs) };
let failed = false;
for (const [name, control] of Object.entries(CONTROLS)) {
  try {
    verify(control.inputs());
    results[name] = 'passed: the control did not fail';
    failed = true;
  } catch (error) {
    results[name] = control.refusal.test(error.message)
      ? `refused: ${error.message}`
      : `refused for another reason: ${error.message}`;
    failed ||= !control.refusal.test(error.message);
  }
}
console.log(JSON.stringify(results, null, 2));
if (failed) process.exitCode = 1;
