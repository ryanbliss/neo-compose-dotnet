#!/usr/bin/env node
// T627: re-applies record.json to T625's commit's samples/HelloWorld/neo
// and compares the result with a commit's.
//
//   node evidence/task-627/replay.mjs [--commit <tree-ish>]
//
// The commit (default HEAD) passes when its samples/HelloWorld/neo tree is
// the record laid on the base's exactly, every path outside that folder and
// the record's evidence directory is the base's, no id reference in the
// result's source dangles, no non-system `@id` is declared twice in it and
// no dialogue binds one value under two names. Before that, T625's own
// replay (evidence/task-625/replay.mjs) must pass on the base, and this
// applier must lay T625's record on T625's base exactly as T625's does.
//
// The edit rule is T625's (evidence/task-625/replay.mjs `applyEntries`),
// widened so an edit's old text may span lines: T625's lays an edit within
// one line, so it cannot delete one. An old text that does not match the
// text at its line and column, as laid so far, refuses; a file's edits are
// laid from its last line and column to its first, so every position is the
// base's and the text before it is the base's; of two edits at one place,
// the later entry's is laid first. An edit within one line lays as T625's
// does, which the T625 check above shows over T625's 70 edits.
//
// Reads Git objects only; writes nothing.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { isDeepStrictEqual, parseArgs } from 'node:util';
import {
  applyEntries as applyT625,
  blobId,
  blobs,
  dangling,
  listing,
  load as loadT625,
  treeId,
  verify as verifyT625,
} from '../task-625/replay.mjs';

export const RECORD = resolve(import.meta.dirname, 'record.json');
const ROOT = resolve(import.meta.dirname, '../..');

const git = (args) =>
  execFileSync('git', args, { cwd: ROOT, maxBuffer: 1 << 30 });

/** `files` (path → text) with `entries`' edits laid; refuses a mismatch. */
export const applyEntries = (files, entries) => {
  const texts = new Map();
  const starts = new Map();
  // Reversed before the stable sort, as T625's: of two edits at one place
  // the later entry's is laid first and the earlier's text ends up first.
  const edits = entries
    .flatMap((entry) =>
      entry.edits.map((edit) => ({ path: entry.path, ...edit })),
    )
    .toReversed()
    .toSorted(
      (a, b) =>
        (a.path < b.path ? -1 : a.path > b.path ? 1 : 0) ||
        b.line - a.line ||
        b.column - a.column,
    );
  for (const edit of edits) {
    if (!texts.has(edit.path)) {
      if (!files.has(edit.path))
        throw new Error(`${edit.path} is not in the source`);
      const text = files.get(edit.path);
      const lineStarts = [0];
      for (
        let at = text.indexOf('\n');
        at !== -1;
        at = text.indexOf('\n', at + 1)
      )
        lineStarts.push(at + 1);
      lineStarts.push(text.length + 1);
      texts.set(edit.path, text);
      starts.set(edit.path, lineStarts);
    }
    const lineStarts = starts.get(edit.path);
    if (edit.line < 1 || edit.line >= lineStarts.length)
      throw new Error(`${edit.path}:${edit.line} is not in the source`);
    const lineLength = lineStarts[edit.line] - 1 - lineStarts[edit.line - 1];
    const text = texts.get(edit.path);
    const at = lineStarts[edit.line - 1] + edit.column - 1;
    if (edit.column - 1 > lineLength || !text.startsWith(edit.old, at))
      throw new Error(
        `${edit.path}:${edit.line}:${edit.column} lacks ${JSON.stringify(edit.old)}`,
      );
    texts.set(
      edit.path,
      text.slice(0, at) + edit.new + text.slice(at + edit.old.length),
    );
  }
  return texts;
};

/** Each non-system `@id` that `texts` declare more than once, with where. */
export const declaredTwice = (texts) => {
  const where = new Map();
  for (const [path, text] of texts)
    for (const [, id] of text.matchAll(/@id\("([0-9a-f-]{36})"\)/g))
      where.set(id, [...(where.get(id) ?? []), path]);
  return [...where]
    .filter(([, paths]) => paths.length > 1)
    .map(([id, paths]) => `@id ${id} is declared twice: ${paths.join(', ')}`);
};

// A dialogue's own binding: a member of the dialogue class, at its indent.
const BINDING = /^ {2}\w+ (\w+) = Reference<\w+>\(id: "([0-9a-f-]{36})"\);$/;

/** Each dialogue in `texts` that binds one value under two names. */
export const boundTwice = (texts) =>
  [...texts]
    .filter(([path]) => path.endsWith('.neoflow'))
    .flatMap(([path, text]) => {
      const names = new Map();
      for (const line of text.split('\n')) {
        const match = BINDING.exec(line);
        if (match !== null)
          names.set(match[2], [...(names.get(match[2]) ?? []), match[1]]);
      }
      return [...names]
        .filter(([, bound]) => bound.length > 1)
        .map(([id, bound]) => `${path} binds ${id} twice: ${bound.join(', ')}`);
    });

const utf8 = (bytes, path) => {
  const text = bytes.toString('utf8');
  if (!Buffer.from(text, 'utf8').equals(bytes))
    throw new Error(`${path} is not UTF-8 text`);
  return text;
};

const within = (map, folder) =>
  new Map(
    [...map]
      .filter(([path]) => path.startsWith(folder))
      .map(([path, entry]) => [path.slice(folder.length), entry]),
  );

/**
 * The record laid on the base's folder: its source texts before and after,
 * and the folder it gives (relative path → { mode, oid }).
 */
export const lay = ({ record, base, read }) => {
  const baseFolder = within(base, `${record.base.path}/`);
  const texts = new Map();
  for (const [path, { oid }] of baseFolder)
    if (
      /\.(neo|neoflow)$/.test(path) ||
      record.entries.some((e) => e.path === path)
    )
      texts.set(path, utf8(read(oid), path));
  const edited = applyEntries(texts, record.entries);
  const folder = new Map(baseFolder);
  for (const [path, text] of edited)
    folder.set(path, {
      mode: baseFolder.get(path).mode,
      oid: blobId(Buffer.from(text, 'utf8')),
    });
  return { baseFolder, texts, edited, folder };
};

/**
 * Judges `commit` (path → { mode, oid }, the whole tree) against `record`
 * laid on `base` (the same) whose blobs `read` returns. Throws on the first
 * failure; returns the reproduced folder's summary.
 */
export const verify = ({ record, base, commit, read }) => {
  const folder = `${record.base.path}/`;
  const evidence = `${record.evidence}/`;
  const laid = lay({ record, base, read });

  const baseTree = treeId(laid.baseFolder);
  if (baseTree !== record.base.tree)
    throw new Error(
      `the base's ${record.base.path} is ${baseTree}, not ${record.base.tree}`,
    );

  for (const path of new Set([...base.keys(), ...commit.keys()])) {
    if (path.startsWith(folder) || path.startsWith(evidence)) continue;
    if (!isDeepStrictEqual(base.get(path), commit.get(path)))
      throw new Error(`${path} changed outside ${record.base.path}`);
  }

  const actual = within(commit, folder);
  const differing = [...new Set([...laid.folder.keys(), ...actual.keys()])]
    .filter(
      (path) => !isDeepStrictEqual(laid.folder.get(path), actual.get(path)),
    )
    .sort();
  if (differing.length > 0)
    throw new Error(
      `the commit's ${record.base.path} differs from the record's at ${differing.join(', ')}`,
    );

  const result = new Map([...laid.texts, ...laid.edited]);
  const refusals = [
    ...dangling(result).map((ref) => `a reference dangles: ${ref}`),
    ...declaredTwice(result),
    ...boundTwice(result),
  ];
  if (refusals.length > 0) throw new Error(refusals.join('; '));

  return {
    tree: treeId(laid.folder),
    entries: record.entries.length,
    edits: record.entries.reduce((n, e) => n + e.edits.length, 0),
    files: [...laid.edited.keys()].filter(
      (p) => laid.edited.get(p) !== laid.texts.get(p),
    ).length,
  };
};

/**
 * T625's replay passes on the base commit, and this applier lays T625's
 * record on T625's base exactly as T625's applier does.
 */
export const verifyBase = (record) => {
  const t625 = loadT625(record.base.commit);
  const summary = verifyT625(t625);
  if (summary.tree !== record.base.tree)
    throw new Error(`T625's replay reproduces ${summary.tree}, not the base`);
  const texts = new Map();
  for (const [path, { oid }] of within(t625.base, `${t625.record.base.path}/`))
    if (/\.(neo|neoflow)$/.test(path))
      texts.set(path, utf8(t625.read(oid), path));
  const theirs = applyT625(texts, t625.record.entries);
  const ours = applyEntries(texts, t625.record.entries);
  const differing = [...new Set([...theirs.keys(), ...ours.keys()])].filter(
    (path) => theirs.get(path) !== ours.get(path),
  );
  if (differing.length > 0)
    throw new Error(
      `this applier lays T625's record unlike T625's at ${differing.join(', ')}`,
    );
  return { ...summary, commit: record.base.commit };
};

/** The record and Git's views of its base and `rev`. */
export const load = (rev) => {
  const record = JSON.parse(readFileSync(RECORD, 'utf8'));
  const base = listing(record.base.commit);
  const commit = listing(rev);
  const bytes = blobs(
    [...base]
      .filter(([path]) => path.startsWith(`${record.base.path}/`))
      .map(([, { oid }]) => oid),
  );
  return { record, base, commit, read: (oid) => bytes.get(oid) };
};

if (import.meta.filename === resolve(process.argv[1] ?? '')) {
  const { values } = parseArgs({
    options: { commit: { type: 'string', default: 'HEAD' } },
  });
  try {
    const inputs = load(values.commit);
    const t625 = verifyBase(inputs.record);
    const result = verify(inputs);
    const committed = git([
      'rev-parse',
      `${values.commit}:${inputs.record.base.path}`,
    ])
      .toString()
      .trim();
    if (committed !== result.tree)
      throw new Error(`the commit's tree is ${committed}, not ${result.tree}`);
    console.log(
      JSON.stringify(
        {
          commit: git(['rev-parse', values.commit]).toString().trim(),
          ...result,
          t625,
        },
        null,
        2,
      ),
    );
  } catch (error) {
    console.error(`replay refuses: ${error.message}`);
    process.exitCode = 1;
  }
}
