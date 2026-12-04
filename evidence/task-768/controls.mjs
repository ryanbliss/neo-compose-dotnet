#!/usr/bin/env node
// T768's faulty controls of check.mjs: its judgement over a commit
// (default HEAD; a tree id judges a staged tree) passes as recorded and
// refuses each fault, laid in memory on the same inputs, with exactly the
// refusals named for it.
//
//   node evidence/task-768/controls.mjs [--commit <tree-ish>]
//
// - `plugin-file`: a file restored under src/NeoComposeConvex/ (the base's
//   package.json).
// - `convex-url`: `public string convexUrl = "";` restored in
//   NeoComposeConfig.cs, before the field that follows it at the base.
// - `unrecorded-edit`: the record without its entry for an edited file
//   (NeoProjectStore.cs).
//
// The two Unity controls (the `using NeoCompose.Convex` line and the
// manifest's plugin entry restored) are runs of the runner; the report
// records them.
import { parseArgs } from 'node:util';
import { blobId, blobs } from '../task-625/replay.mjs';
import { load, verify } from './check.mjs';

const { values } = parseArgs({
  options: { commit: { type: 'string', default: 'HEAD' } },
});
const inputs = load(values.commit);
const { record } = inputs;

/** The inputs with `path`'s text in the commit replaced by `text`. */
const holding = (path, text) => {
  const bytes = Buffer.from(text, 'utf8');
  const oid = blobId(bytes);
  const commit = new Map(inputs.commit);
  commit.set(path, { ...commit.get(path), oid });
  return {
    ...inputs,
    commit,
    read: (wanted) => (wanted === oid ? bytes : inputs.read(wanted)),
  };
};

const PLUGIN_FILE = 'src/NeoComposeConvex/package.json';
const CONFIG = 'src/NeoComposeUnity/Runtime/NeoComposeConfig.cs';
const FIELD = '        public string convexUrl = "";\n\n';
const NEXT = '        /// <summary>\n        /// Master switch for cloud save sync.';
const STORE = 'src/NeoComposeUnity/Runtime/NeoProjectStore.cs';

const config = inputs.read(inputs.commit.get(CONFIG).oid).toString('utf8');
if (config.split(NEXT).length !== 2)
  throw new Error(`the commit's ${CONFIG} lacks the field after convexUrl`);
if (!record.edited.some(({ path }) => path === STORE))
  throw new Error(`the record has no entry for ${STORE}`);

const CONTROLS = {
  'plugin-file': {
    inputs: () => {
      const entry = inputs.base.get(PLUGIN_FILE);
      const bytes = blobs([entry.oid]).get(entry.oid);
      const commit = new Map(inputs.commit);
      commit.set(PLUGIN_FILE, entry);
      return {
        ...inputs,
        commit,
        read: (wanted) => (wanted === entry.oid ? bytes : inputs.read(wanted)),
      };
    },
    refusals: [
      /^src\/NeoComposeConvex\/package\.json is under src\/NeoComposeConvex\/$/,
      /^src\/NeoComposeConvex\/package\.json is recorded deleted$/,
      /^src\/NeoComposeConvex\/package\.json mentions unrecorded: "name": "com\.ryanbliss\.neocompose\.convex",$/,
      /^src\/NeoComposeConvex\/package\.json is recorded but unchanged$/,
    ],
  },
  'convex-url': {
    inputs: () => holding(CONFIG, config.replace(NEXT, FIELD + NEXT)),
    refusals: [
      /^src\/NeoComposeUnity\/Runtime\/NeoComposeConfig\.cs still holds "convexUrl"$/,
      /^src\/NeoComposeUnity\/Runtime\/NeoComposeConfig\.cs mentions unrecorded: public string convexUrl = "";$/,
    ],
  },
  'unrecorded-edit': {
    inputs: () => ({
      ...inputs,
      record: {
        ...record,
        edited: record.edited.filter(({ path }) => path !== STORE),
      },
    }),
    refusals: [
      /^src\/NeoComposeUnity\/Runtime\/NeoProjectStore\.cs changed but is not recorded$/,
    ],
  },
};

const recorded = verify(inputs);
console.log(
  `recorded:        passes (${recorded.changed} paths changed: ${recorded.deleted} deleted, ${recorded.edited} edited, the rest evidence)`,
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
    `${`${name}:`.padEnd(16)} ${
      refusals.length === 0 ? 'PASSED (expected a refusal)' : 'refused'
    }${matches ? '' : ' (NOT the named refusals)'}: ${refusals.join('\n' + ' '.repeat(17))}`,
  );
}
if (failed) process.exitCode = 1;
