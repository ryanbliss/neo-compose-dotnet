#!/usr/bin/env node
// T625: re-applies record.json to the base commit's samples/HelloWorld/neo
// and compares the result with a commit's.
//
//   node evidence/task-625/replay.mjs [--commit <tree-ish>] [--t607 <edits.json>]
//
// The commit (default HEAD) passes when its samples/HelloWorld/neo tree is
// the record laid on the base's exactly, every path outside that folder and
// the record's evidence directory is the base's, and no id reference in the
// result's .neo source dangles. `--t607` also checks the record's T607
// entries against T607's list (neo-graph-object-db
// experiment/neo-authoring/helloworld-0.81.9/edits.json): its SHA-256, and
// every entry verbatim, the excluded one included.
//
// The edit rule is T607's applier's (neo-graph-object-db
// packages/neo-language/test/frontend/support/pinned-sources.ts `applyEdits`
// at 7c4a7c56), ported here because this repository cannot import that one:
// an old text that does not match refuses, and a file's edits are laid from
// its last line and column to its first, so every position is the base's;
// of two edits at one place, the later entry's is laid first.
//
// Reads Git objects only; writes nothing.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { isDeepStrictEqual, parseArgs } from 'node:util';

export const RECORD = resolve(import.meta.dirname, 'record.json');
const ROOT = resolve(import.meta.dirname, '../..');

const git = (args, input) =>
  execFileSync('git', args, {
    cwd: ROOT,
    input,
    maxBuffer: 1 << 30,
  });

/** Every blob of `rev`'s whole tree: path → { mode, oid }. */
export const listing = (rev) => {
  const out = new Map();
  for (const line of git(['ls-tree', '-r', '-z', '--full-tree', rev])
    .toString('utf8')
    .split('\0')) {
    if (line === '') continue;
    const tab = line.indexOf('\t');
    const [mode, type, oid] = line.slice(0, tab).split(' ');
    if (type !== 'blob') throw new Error(`${line.slice(tab + 1)} is a ${type}`);
    out.set(line.slice(tab + 1), { mode, oid });
  }
  return out;
};

/** The blobs `oids` name: oid → bytes. */
export const blobs = (oids) => {
  const unique = [...new Set(oids)];
  const out = new Map();
  const batch = git(['cat-file', '--batch'], `${unique.join('\n')}\n`);
  let at = 0;
  for (const oid of unique) {
    const end = batch.indexOf(0x0a, at);
    const [got, type, size] = batch.subarray(at, end).toString().split(' ');
    if (got !== oid || type !== 'blob') throw new Error(`cat-file: ${oid}`);
    out.set(oid, batch.subarray(end + 1, end + 1 + Number(size)));
    at = end + 2 + Number(size);
  }
  return out;
};

const sha1 = (...parts) => {
  const hash = createHash('sha1');
  for (const part of parts) hash.update(part);
  return hash.digest();
};

export const blobId = (bytes) =>
  sha1(`blob ${bytes.length}\0`, bytes).toString('hex');

/** Git's tree id of `files` (relative path → { mode, oid }). */
export const treeId = (files) => {
  const node = new Map();
  for (const [path, entry] of files) {
    const parts = path.split('/');
    let dir = node;
    for (const part of parts.slice(0, -1)) {
      if (!dir.has(part)) dir.set(part, new Map());
      dir = dir.get(part);
    }
    dir.set(parts.at(-1), entry);
  }
  const hash = (dir) => {
    const entries = [...dir].map(([name, entry]) =>
      entry instanceof Map
        ? { name, key: `${name}/`, mode: '40000', oid: hash(entry) }
        : { name, key: name, ...entry },
    );
    entries.sort((a, b) =>
      Buffer.compare(Buffer.from(a.key), Buffer.from(b.key)),
    );
    const body = Buffer.concat(
      entries.flatMap((e) => [
        Buffer.from(`${e.mode} ${e.name}\0`),
        Buffer.from(e.oid, 'hex'),
      ]),
    );
    return sha1(`tree ${body.length}\0`, body).toString('hex');
  };
  return hash(node);
};

/** `files` (path → text) with `entries`' edits laid; refuses a mismatch. */
export const applyEntries = (files, entries) => {
  const lines = new Map();
  // Reversed before the stable sort, so of two edits at one place the
  // later entry's is laid first and the earlier's text ends up first.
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
    if (!lines.has(edit.path)) {
      if (!files.has(edit.path))
        throw new Error(`${edit.path} is not in the source`);
      lines.set(edit.path, files.get(edit.path).split('\n'));
    }
    const fileLines = lines.get(edit.path);
    const text = fileLines[edit.line - 1];
    if (text === undefined)
      throw new Error(`${edit.path}:${edit.line} is not in the source`);
    if (!text.startsWith(edit.old, edit.column - 1))
      throw new Error(
        `${edit.path}:${edit.line}:${edit.column} lacks ${JSON.stringify(edit.old)}`,
      );
    fileLines[edit.line - 1] =
      text.slice(0, edit.column - 1) +
      edit.new +
      text.slice(edit.column - 1 + edit.old.length);
  }
  return new Map([...lines].map(([path, l]) => [path, l.join('\n')]));
};

const DECLARED = /@id\("([0-9a-f-]{36})"\)/g;
const REFERENCED = /\bid: "([0-9a-f-]{36})"/g;

/** Each `path:id` reference in `texts` that no `@id` among them declares. */
export const dangling = (texts) => {
  const declared = new Set();
  for (const text of texts.values())
    for (const [, id] of text.matchAll(DECLARED)) declared.add(id);
  return [...texts].flatMap(([path, text]) =>
    [...text.matchAll(REFERENCED)]
      .filter(([, id]) => !declared.has(id))
      .map(([, id]) => `${path}:${id}`),
  );
};

const utf8 = (bytes, path) => {
  const text = bytes.toString('utf8');
  if (!Buffer.from(text, 'utf8').equals(bytes))
    throw new Error(`${path} is not UTF-8 text`);
  return text;
};

/**
 * Judges `commit` (path → { mode, oid }, the whole tree) against `record`
 * laid on `base` (the same) whose blobs `read` returns. Throws on the first
 * failure; returns the reproduced folder's summary.
 */
export const verify = ({ record, base, commit, read }) => {
  const folder = `${record.base.path}/`;
  const evidence = `${record.evidence}/`;
  const within = (map) =>
    new Map(
      [...map]
        .filter(([path]) => path.startsWith(folder))
        .map(([path, entry]) => [path.slice(folder.length), entry]),
    );

  const baseFolder = within(base);
  const baseTree = treeId(baseFolder);
  if (baseTree !== record.base.tree)
    throw new Error(
      `the base's ${record.base.path} is ${baseTree}, not ${record.base.tree}`,
    );

  for (const path of new Set([...base.keys(), ...commit.keys()])) {
    if (path.startsWith(folder) || path.startsWith(evidence)) continue;
    if (!isDeepStrictEqual(base.get(path), commit.get(path)))
      throw new Error(`${path} changed outside ${record.base.path}`);
  }

  const texts = new Map();
  for (const [path, { oid }] of baseFolder)
    if (/\.(neo|neoflow)$/.test(path) || record.entries.some((e) => e.path === path))
      texts.set(path, utf8(read(oid), path));
  const edited = applyEntries(texts, record.entries);

  const expected = new Map(baseFolder);
  for (const [path, text] of edited)
    expected.set(path, {
      mode: baseFolder.get(path).mode,
      oid: blobId(Buffer.from(text, 'utf8')),
    });
  const actual = within(commit);
  const differing = [...new Set([...expected.keys(), ...actual.keys()])]
    .filter((path) => !isDeepStrictEqual(expected.get(path), actual.get(path)))
    .sort();
  if (differing.length > 0)
    throw new Error(
      `the commit's ${record.base.path} differs from the record's at ${differing.join(', ')}`,
    );
  const tree = treeId(expected);

  const lost = dangling(new Map([...texts, ...edited]));
  if (lost.length > 0)
    throw new Error(`references dangle in the result: ${lost.join(', ')}`);

  return {
    tree,
    entries: record.entries.length,
    edits: record.entries.reduce((n, e) => n + e.edits.length, 0),
    files: [...edited.keys()].filter((p) => edited.get(p) !== texts.get(p))
      .length,
  };
};

/** The record's T607 entries are T607's list's, verbatim and complete. */
export const verifyT607 = (record, listBytes) => {
  const sha256 = createHash('sha256').update(listBytes).digest('hex');
  if (sha256 !== record.sources.T607.sha256)
    throw new Error(`T607's list is ${sha256}, not the record's`);
  const list = JSON.parse(listBytes.toString('utf8'));
  const taken = [...record.entries, ...record.excluded].filter(
    (entry) => entry.source.list === 'T607',
  );
  for (const { source, ...entry } of taken)
    if (!isDeepStrictEqual(entry, list.entries[source.index]))
      throw new Error(`entry ${source.index} is not T607's`);
  const indices = taken.map((entry) => entry.source.index).sort((a, b) => a - b);
  if (!isDeepStrictEqual(indices, list.entries.map((_, i) => i)))
    throw new Error(`the record does not take each of T607's entries once`);
  const excluded = record.excluded.map((entry) => entry.kind);
  if (!isDeepStrictEqual(excluded, ['dangling-lookup']))
    throw new Error(`the record excludes ${excluded.join(', ')}`);
  return { entries: taken.length - record.excluded.length, sha256 };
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
    options: {
      commit: { type: 'string', default: 'HEAD' },
      t607: { type: 'string' },
    },
  });
  try {
    const inputs = load(values.commit);
    const result = verify(inputs);
    const committed = git([
      'rev-parse',
      `${values.commit}:${inputs.record.base.path}`,
    ])
      .toString()
      .trim();
    if (committed !== result.tree)
      throw new Error(`the commit's tree is ${committed}, not ${result.tree}`);
    const t607 =
      values.t607 === undefined
        ? undefined
        : verifyT607(inputs.record, readFileSync(values.t607));
    console.log(
      JSON.stringify(
        {
          commit: git(['rev-parse', values.commit]).toString().trim(),
          ...result,
          ...(t607 === undefined ? {} : { t607 }),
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
