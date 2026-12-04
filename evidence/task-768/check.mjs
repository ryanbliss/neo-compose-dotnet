#!/usr/bin/env node
// T768: judges a commit's removal of the Convex plugin and the Convex URL
// against record.json.
//
//   node evidence/task-768/check.mjs [--commit <tree-ish>] [--after-merge]
//
// The commit (default HEAD; a tree id judges a staged tree) passes when:
//
// - no path lies under the record's plugin folder (src/NeoComposeConvex/);
// - no recorded deleted path is present;
// - every recorded edited file is present and holds none of its `absent`
//   strings;
// - the scan finds the record's names only in the recorded mentions: each
//   scanned file's matching lines, trimmed, are its recorded lines;
// - and, unless --after-merge, the diff from the record's base is exactly
//   the record: the changed paths are the deleted and edited paths plus
//   files under the record's evidence directory, every deleted path was
//   the base's, and every recorded mention is still found.
//
// --after-merge is for a later commit of the branch, such as the owner's
// next upstream tag merge: it keeps every judgement but the last, because
// that commit's diff from the base holds others' changes too.
//
// It collects every refusal and reports them together. Git's readers are
// T625's, imported unchanged. Reads Git objects only; writes nothing.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { basename, resolve } from 'node:path';
import { isDeepStrictEqual, parseArgs } from 'node:util';
import { blobs, listing } from '../task-625/replay.mjs';

export const RECORD = resolve(import.meta.dirname, 'record.json');
const ROOT = resolve(import.meta.dirname, '../..');

const git = (args) =>
  execFileSync('git', args, { cwd: ROOT, maxBuffer: 1 << 30 });

/** Every path whose entry differs between `base` and `commit`. */
const changed = (base, commit) =>
  [...new Set([...base.keys(), ...commit.keys()])]
    .filter((path) => !isDeepStrictEqual(base.get(path), commit.get(path)))
    .sort();

/** Whether the scan reads `path`. */
export const scanned = ({ excluded }, path) =>
  !excluded.prefixes.some((prefix) => path.startsWith(prefix)) &&
  !excluded.files.includes(path) &&
  !excluded.basenames.includes(basename(path));

const escape = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

/** The scan's matcher: any recorded name, case-insensitively. */
export const matcher = ({ names }) =>
  new RegExp(names.map(escape).join('|'), 'i');

/** Each scanned text file's matching lines, trimmed: path → lines. */
export const mentions = (scan, files, read) => {
  const match = matcher(scan);
  const found = {};
  for (const [path, { oid }] of [...files].sort(([a], [b]) =>
    a < b ? -1 : a > b ? 1 : 0,
  )) {
    if (!scanned(scan, path)) continue;
    const bytes = read(oid);
    if (bytes.includes(0)) continue;
    const lines = bytes
      .toString('utf8')
      .split('\n')
      .filter((line) => match.test(line))
      .map((line) => line.trim());
    if (lines.length > 0) found[path] = lines;
  }
  return found;
};

/** The lines of `left` not matched one for one in `right`. */
const missing = (left, right) => {
  const rest = [...right];
  return left.filter((line) => {
    const at = rest.indexOf(line);
    if (at < 0) return true;
    rest.splice(at, 1);
    return false;
  });
};

/**
 * Judges `commit` against `record` laid on `base`. Throws every refusal
 * one per line; returns what it found.
 */
export const verify = ({ record, base, commit, read, afterMerge = false }) => {
  const refusals = [];
  for (const path of commit.keys())
    if (path.startsWith(record.plugin))
      refusals.push(`${path} is under ${record.plugin}`);
  for (const path of record.deleted)
    if (commit.has(path)) refusals.push(`${path} is recorded deleted`);
  for (const { path, absent } of record.edited) {
    const entry = commit.get(path);
    if (entry === undefined) {
      refusals.push(`${path} is recorded edited but missing`);
      continue;
    }
    const text = read(entry.oid).toString('utf8');
    for (const part of absent)
      if (text.includes(part))
        refusals.push(`${path} still holds ${JSON.stringify(part)}`);
  }
  const found = mentions(record.scan, commit, read);
  const recorded = record.scan.mentions;
  for (const [path, lines] of Object.entries(found))
    for (const line of missing(lines, recorded[path] ?? []))
      refusals.push(`${path} mentions unrecorded: ${line}`);
  const paths = changed(base, commit);
  if (!afterMerge) {
    for (const [path, lines] of Object.entries(recorded))
      for (const line of missing(lines, found[path] ?? []))
        refusals.push(`${path} lacks the recorded mention: ${line}`);
    const expected = new Set([
      ...record.deleted,
      ...record.edited.map(({ path }) => path),
    ]);
    for (const path of paths)
      if (!expected.has(path) && !path.startsWith(`${record.evidence}/`))
        refusals.push(`${path} changed but is not recorded`);
    for (const path of expected)
      if (!paths.includes(path))
        refusals.push(`${path} is recorded but unchanged`);
    for (const path of record.deleted)
      if (!base.has(path)) refusals.push(`${path} is not the base's`);
  }
  if (refusals.length > 0) throw new Error(refusals.join('\n'));
  return {
    changed: paths.length,
    deleted: record.deleted.length,
    edited: record.edited.length,
    mentions: found,
  };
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
  const bytes = blobs([...commit.values()].map(({ oid }) => oid));
  return { record, base, commit, read: (oid) => bytes.get(oid) };
};

if (import.meta.filename === resolve(process.argv[1] ?? '')) {
  const { values } = parseArgs({
    options: {
      commit: { type: 'string', default: 'HEAD' },
      'after-merge': { type: 'boolean', default: false },
    },
  });
  try {
    const inputs = load(values.commit);
    const result = verify({ ...inputs, afterMerge: values['after-merge'] });
    console.log(
      JSON.stringify(
        {
          commit: git(['rev-parse', values.commit]).toString().trim(),
          base: inputs.record.base.commit,
          afterMerge: values['after-merge'],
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
