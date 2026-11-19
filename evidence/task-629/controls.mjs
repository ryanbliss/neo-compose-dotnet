#!/usr/bin/env node
// T629's faulty controls: replay.mjs's judgement over a commit (default
// HEAD) passes as recorded and refuses each fault, laid in memory on the
// same inputs, with exactly the refusals named for it.
//
//   node evidence/task-629/controls.mjs [--commit <tree-ish>]
//
// - `old-text`: a lookup edit whose old text no longer matches the base.
// - `outside`: the commit with a change outside samples/HelloWorld/neo
//   (README.md's blob replaced).
// - `root-under-default`: the root's entry under the class default's
//   88c0d53b-…, the lookups naming 4089fea4-… as recorded.
// - `lookup-kept`: the record without DefaultObjectLayer's lookup edit, so
//   that lookup still names 88c0d53b-…, T627's form for it (T626
//   blocker 3).
// - `class-default-changed`: the record with an edit giving the class
//   default's entry another `@id`, which the pin refuses as protected (the
//   2026-11-19 review). The system copies' lookups then dangle too.
//
// In the last three the faulty record's result is put in the commit, so
// only the content checks can refuse.
import { parseArgs } from 'node:util';
import { lay } from '../task-627/replay.mjs';
import { load, verify } from './replay.mjs';

const { values } = parseArgs({
  options: { commit: { type: 'string', default: 'HEAD' } },
});
const inputs = load(values.commit);
const { record } = inputs;
const folder = `${record.base.path}/`;
const [DEFAULT] = record.classDefault.entries;
const [ROOT_ENTRY] = record.rootEntries;
const OTHER = '00000000-0000-4000-8000-000000000629';

/** The inputs with `entries` recorded and a commit that holds their result. */
const holding = (entries) => {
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
    inputs: () => ({
      ...inputs,
      record: {
        ...record,
        entries: record.entries.map((entry) =>
          entry.path === 'Classes/BackgroundTileLayer.neo'
            ? {
                ...entry,
                edits: entry.edits.map((edit) => ({
                  ...edit,
                  old: OTHER,
                })),
              }
            : entry,
        ),
      },
    }),
    refusals: [
      /^Classes\/BackgroundTileLayer\.neo:15:93 lacks "00000000-0000-4000-8000-000000000629"$/,
    ],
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
    refusals: [/^README\.md changed outside samples\/HelloWorld\/neo$/],
  },
  'root-under-default': {
    inputs: () =>
      holding(
        record.entries.map((entry) =>
          entry.kind === 'root-entry'
            ? {
                ...entry,
                edits: entry.edits.map((edit) => ({
                  ...edit,
                  new: edit.new.replace(ROOT_ENTRY, DEFAULT),
                })),
              }
            : entry,
        ),
      ),
    refusals: [
      /^the root entry is not T627's removed text at Root\.neo:383:1 with 88c0d53b-94ee-4f48-839b-9148d07828fb as 4089fea4-93bb-4a6a-8746-cb1078328783$/,
      /^a reference dangles: Classes\/BackgroundTileLayer\.neo:4089fea4-93bb-4a6a-8746-cb1078328783$/,
      /^a reference dangles: Classes\/CollisionTileLayer\.neo:4089fea4-93bb-4a6a-8746-cb1078328783$/,
      /^a reference dangles: Classes\/DefaultObjectLayer\.neo:4089fea4-93bb-4a6a-8746-cb1078328783$/,
      /^@id 88c0d53b-94ee-4f48-839b-9148d07828fb is declared twice: Classes\/Assets\.neo, Root\.neo$/,
      /^the root's SortingLayers \(Root\.neo:383\) holds \[88c0d53b-94ee-4f48-839b-9148d07828fb\], not \[4089fea4-93bb-4a6a-8746-cb1078328783\]$/,
      /^Classes\/BackgroundTileLayer\.neo:15 names sorting layer 4089fea4-93bb-4a6a-8746-cb1078328783, which root\.Assets\.SortingLayers does not hold$/,
      /^Classes\/CollisionTileLayer\.neo:15 names sorting layer 4089fea4-93bb-4a6a-8746-cb1078328783, which root\.Assets\.SortingLayers does not hold$/,
      /^Classes\/DefaultObjectLayer\.neo:15 names sorting layer 4089fea4-93bb-4a6a-8746-cb1078328783, which root\.Assets\.SortingLayers does not hold$/,
    ],
  },
  'lookup-kept': {
    inputs: () =>
      holding(
        record.entries.filter(
          (entry) => entry.path !== 'Classes/DefaultObjectLayer.neo',
        ),
      ),
    refusals: [
      /^Classes\/DefaultObjectLayer\.neo:15 names sorting layer 88c0d53b-94ee-4f48-839b-9148d07828fb, which root\.Assets\.SortingLayers does not hold$/,
    ],
  },
  'class-default-changed': {
    inputs: () =>
      holding([
        ...record.entries,
        {
          kind: 'fault',
          path: 'Classes/Assets.neo',
          edits: [{ line: 43, column: 10, old: DEFAULT, new: OTHER }],
        },
      ]),
    refusals: [
      /^a reference dangles: Classes\/System\/NeoObjectLayer\.neo:88c0d53b-94ee-4f48-839b-9148d07828fb$/,
      /^a reference dangles: Classes\/System\/NeoTileLayer\.neo:88c0d53b-94ee-4f48-839b-9148d07828fb$/,
      /^the class default Classes\/Assets\.neo holds \[00000000-0000-4000-8000-000000000629\], not \[88c0d53b-94ee-4f48-839b-9148d07828fb\]$/,
    ],
  },
};

/** Whether `message`'s refusals match `patterns` one to one, in order. */
const matches = (message, patterns) => {
  const parts = message.split('; ');
  return (
    parts.length === patterns.length &&
    parts.every((part, at) => patterns[at].test(part))
  );
};

const results = { recorded: verify(inputs) };
let failed = false;
for (const [name, control] of Object.entries(CONTROLS)) {
  try {
    verify(control.inputs());
    results[name] = 'passed: the control did not fail';
    failed = true;
  } catch (error) {
    const own = matches(error.message, control.refusals);
    results[name] = own
      ? `refused: ${error.message}`
      : `refused for another reason: ${error.message}`;
    failed ||= !own;
  }
}
console.log(JSON.stringify(results, null, 2));
if (failed) process.exitCode = 1;
