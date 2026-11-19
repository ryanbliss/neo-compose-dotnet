#!/usr/bin/env node
// T634: compares a commit's diff from T629's commit with record.json.
//
//   node evidence/task-634/check.mjs [--commit <tree-ish>]
//
// The commit (default HEAD) passes when:
//
// - its edit.diff is the recorded source, by SHA-256;
// - its text of the record's path is the base's with that diff laid;
// - that text's TearDown calls ClearPreview() before DestroyImmediate,
//   each once;
// - every other path it changes, adds or removes is under the record's
//   evidence directory;
// - its samples/HelloWorld/neo tree is still the base's.
//
// It collects every refusal and reports them together. Git's readers are
// T625's, imported unchanged. Reads Git objects only; writes nothing.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { isDeepStrictEqual, parseArgs } from 'node:util';
import { blobs, listing, treeId } from '../task-625/replay.mjs';

export const RECORD = resolve(import.meta.dirname, 'record.json');
const ROOT = resolve(import.meta.dirname, '../..');

const git = (args) =>
  execFileSync('git', args, { cwd: ROOT, maxBuffer: 1 << 30 });

const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');

const COMMAND = /^(\d+)(?:,(\d+))?([acd])(\d+)(?:,(\d+))?$/;

/** `text` with the normal-format `diff` laid; refuses a mismatch. */
export const layDiff = (text, diff) => {
  const lines = text.split('\n');
  const script = diff.split('\n');
  if (script.at(-1) === '') script.pop();
  const hunks = [];
  for (let at = 0; at < script.length;) {
    const match = COMMAND.exec(script[at]);
    if (match === null) throw new Error(`diff line ${at + 1} is not a command`);
    const [, from, to = from, kind] = match;
    const removed = [];
    const added = [];
    for (at += 1; at < script.length && !COMMAND.test(script[at]); at += 1) {
      const line = script[at];
      if (line.startsWith('< ')) removed.push(line.slice(2));
      else if (line.startsWith('> ')) added.push(line.slice(2));
      else if (line !== '---')
        throw new Error(`diff line ${at + 1} is neither < nor >`);
    }
    // 'a' appends after line `from`; 'c' and 'd' cover lines from..to.
    const start = kind === 'a' ? Number(from) : Number(from) - 1;
    const count = kind === 'a' ? 0 : Number(to) - Number(from) + 1;
    if (!isDeepStrictEqual(lines.slice(start, start + count), removed))
      throw new Error(`diff ${match[0]}'s < lines are not the base's`);
    hunks.push({ start, count, added });
  }
  for (const { start, count, added } of hunks.reverse())
    lines.splice(start, count, ...added);
  return lines.join('\n');
};

/** The body of `method`'s `{ … }` block in `text`, braces balanced. */
const body = (text, method) => {
  const declared = text.indexOf(` ${method}()`);
  if (declared < 0) throw new Error(`there is no ${method}()`);
  const open = text.indexOf('{', declared);
  let depth = 0;
  for (let at = open; at < text.length; at += 1) {
    if (text[at] === '{') depth += 1;
    else if (text[at] === '}' && --depth === 0) return text.slice(open, at + 1);
  }
  throw new Error(`${method}() is not closed`);
};

const count = (text, part) => text.split(part).length - 1;

/** Refusals of `text`'s order: `first` once, then `then` once. */
export const orderRefusals = ({ method, first, then }, text) => {
  let block;
  try {
    block = body(text, method);
  } catch (error) {
    return [error.message];
  }
  const refusals = [first, then]
    .filter((call) => count(block, call) !== 1)
    .map((call) => `${method} calls ${call} ${count(block, call)} times`);
  if (refusals.length === 0 && block.indexOf(first) > block.indexOf(then))
    refusals.push(`${method} calls ${first} after ${then}`);
  return refusals;
};

/** Every path whose entry differs between `base` and `commit`. */
const changed = (base, commit) =>
  [...new Set([...base.keys(), ...commit.keys()])]
    .filter((path) => !isDeepStrictEqual(base.get(path), commit.get(path)))
    .sort();

/** The tree id of the entries of `files` under `folder`. */
const folderTree = (files, folder) =>
  treeId(
    new Map(
      [...files]
        .filter(([path]) => path.startsWith(`${folder}/`))
        .map(([path, entry]) => [path.slice(folder.length + 1), entry]),
    ),
  );

/**
 * Judges `commit` against `record` laid on `base`. Throws every refusal
 * one per line; returns what it found.
 */
export const verify = ({ record, base, commit, read }) => {
  const refusals = [];
  const text = (files, path) => {
    const entry = files.get(path);
    if (entry === undefined) throw new Error(`${path} is missing`);
    return read(entry.oid);
  };
  let diff;
  try {
    diff = text(commit, record.edit.diff);
    if (sha256(diff) !== record.edit.sha256)
      throw new Error(`${record.edit.diff} is not the recorded source`);
  } catch (error) {
    refusals.push(error.message);
  }
  try {
    const committed = text(commit, record.path).toString('utf8');
    if (diff !== undefined) {
      const laid = layDiff(
        text(base, record.path).toString('utf8'),
        diff.toString('utf8'),
      );
      if (committed !== laid)
        refusals.push(`${record.path} is not the base's with the record laid`);
    }
    refusals.push(...orderRefusals(record.order, committed));
  } catch (error) {
    refusals.push(error.message);
  }
  const paths = changed(base, commit);
  refusals.push(
    ...paths
      .filter(
        (path) =>
          path !== record.path && !path.startsWith(`${record.evidence}/`),
      )
      .map(
        (path) =>
          `${path} changed outside ${record.path} and ${record.evidence}`,
      ),
  );
  const neo = folderTree(commit, record.base.neo.path);
  if (neo !== record.base.neo.tree)
    refusals.push(
      `the ${record.base.neo.path} tree is ${neo}, not ${record.base.neo.tree}`,
    );
  if (refusals.length > 0) throw new Error(refusals.join('\n'));
  return { changed: paths, neo };
};

/** The record and Git's views of the base and `rev`. */
export const load = (rev) => {
  const record = JSON.parse(readFileSync(RECORD, 'utf8'));
  if (
    git(['rev-parse', `${record.base.commit}^{commit}`])
      .toString()
      .trim() !== record.base.commit
  )
    throw new Error(`the base ${record.base.commit} is not a commit`);
  const base = listing(record.base.commit);
  const commit = listing(rev);
  const wanted = [record.path, record.edit.diff];
  const bytes = blobs(
    [base, commit].flatMap((files) =>
      wanted
        .filter((path) => files.has(path))
        .map((path) => files.get(path).oid),
    ),
  );
  return { record, base, commit, read: (oid) => bytes.get(oid) };
};

if (import.meta.filename === resolve(process.argv[1] ?? '')) {
  const { values } = parseArgs({
    options: { commit: { type: 'string', default: 'HEAD' } },
  });
  try {
    const inputs = load(values.commit);
    const result = verify(inputs);
    const committed = git([
      'rev-parse',
      `${values.commit}:${inputs.record.base.neo.path}`,
    ])
      .toString()
      .trim();
    if (committed !== result.neo)
      throw new Error(
        `Git's ${inputs.record.base.neo.path} tree is ${committed}, not ${result.neo}`,
      );
    console.log(
      JSON.stringify(
        {
          commit: git(['rev-parse', values.commit]).toString().trim(),
          base: inputs.record.base.commit,
          ...result,
        },
        null,
        2,
      ),
    );
  } catch (error) {
    console.error(`check refuses: ${error.message}`);
    process.exitCode = 1;
  }
}
