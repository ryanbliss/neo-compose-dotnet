#!/usr/bin/env node
// T627's faulty controls: replay.mjs's judgement over a commit (default
// HEAD) passes as recorded and refuses each fault, laid in memory on the
// same inputs, for its own reason.
//
//   node evidence/task-627/controls.mjs [--commit <tree-ish>]
//
// - `old-text`: an entry whose old text no longer matches the base.
// - `outside`: the commit with a change outside samples/HelloWorld/neo
//   (README.md's blob replaced).
// - `restatement-kept`: the record without its sorting-layers-default entry,
//   and a commit that holds that record's result, so only the duplicate
//   `@id` check can refuse it.
// - `both-bindings`: the record without its one-binding entry, and a commit
//   that holds that record's result, so only the binding check can refuse it.
import { parseArgs } from 'node:util';
import { lay, load, verify } from './replay.mjs';

const { values } = parseArgs({
  options: { commit: { type: 'string', default: 'HEAD' } },
});
const inputs = load(values.commit);
const { record } = inputs;
const folder = `${record.base.path}/`;

/** The inputs with `kind`'s entry left out and a commit that holds that. */
const without = (kind) => {
  const entries = record.entries.filter((entry) => entry.kind !== kind);
  if (entries.length !== record.entries.length - 1)
    throw new Error(`the record has no one ${kind} entry`);
  const faulty = { ...record, entries };
  const commit = new Map(
    [...inputs.commit].filter(([path]) => !path.startsWith(folder)),
  );
  for (const [path, entry] of lay({ ...inputs, record: faulty }).folder)
    commit.set(`${folder}${path}`, entry);
  return { ...inputs, record: faulty, commit };
};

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
    refusal: /^Root\.neo:383:1 lacks /,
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
  'restatement-kept': {
    inputs: () => without('sorting-layers-default'),
    refusal:
      /^@id 88c0d53b-94ee-4f48-839b-9148d07828fb is declared twice: Classes\/Assets\.neo, Root\.neo$/,
  },
  'both-bindings': {
    inputs: () => without('one-binding'),
    refusal:
      /^Dialogues\/CapitolOGIntro\.neoflow binds ca105d9d-2885-4f33-80d4-206d5e207173 twice: EarthOGSouvenirHat, EarthOGSouvenirHat_IfCanAfford$/,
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
