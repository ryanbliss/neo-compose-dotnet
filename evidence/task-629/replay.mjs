#!/usr/bin/env node
// T629: re-applies record.json to T627's commit's samples/HelloWorld/neo
// and compares the result with a commit's.
//
//   node evidence/task-629/replay.mjs [--commit <tree-ish>]
//
// The commit (default HEAD) passes T627's judgement of a record
// (evidence/task-627/replay.mjs `verify`): its samples/HelloWorld/neo tree
// is the record laid on the base's exactly, every path outside that folder
// and the record's evidence directory is the base's, no id reference
// dangles, no non-system `@id` is declared twice and no dialogue binds one
// value under two names. Then, in the result's source:
//
// - the class default `Assets.SortingLayers` holds exactly the record's
//   `classDefault` entries, so its `@id` is unchanged;
// - the root value restates `SortingLayers` once, holding exactly the
//   record's `rootEntries`;
// - every layer lookup outside `Classes/System/` names an entry the root's
//   `SortingLayers` holds, and there is at least one.
//
// The restored text must be the text T627's record removed, at the place
// it removed it, with the class default's entry id replaced by the root's.
// Before that, T627's own replay must pass on the base.
//
// The edit rule is T627's, imported unchanged. Reads Git objects only;
// writes nothing.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { isDeepStrictEqual, parseArgs } from 'node:util';
import { blobs, listing } from '../task-625/replay.mjs';
import {
  lay,
  load as loadT627,
  verify as verifyT627,
  verifyBase as verifyT627Base,
} from '../task-627/replay.mjs';

export const RECORD = resolve(import.meta.dirname, 'record.json');
const ROOT = resolve(import.meta.dirname, '../..');

const git = (args) =>
  execFileSync('git', args, { cwd: ROOT, maxBuffer: 1 << 30 });

const ENTRY_ID = /@id\("([0-9a-f-]{36})"\)/g;
const LOOKUP = /Reference<NeoSortingLayer>\(id: "([0-9a-f-]{36})"\)/g;

const lineOf = (text, at) => text.slice(0, at).split('\n').length;

/** The text of the `[ … ]` list opening at `open`, brackets balanced. */
const bracketed = (text, open, where) => {
  let depth = 0;
  for (let at = open; at < text.length; at += 1) {
    if (text[at] === '[') depth += 1;
    else if (text[at] === ']' && --depth === 0) return text.slice(open, at + 1);
  }
  throw new Error(`${where}'s SortingLayers list is not closed`);
};

/** The entry ids each `SortingLayers = [ … ]` in `text` holds. */
const restatements = (text, where) =>
  [...text.matchAll(/\bSortingLayers = \[/g)].map((match) => ({
    line: lineOf(text, match.index),
    entries: [
      ...bracketed(text, match.index + match[0].length - 1, where).matchAll(
        ENTRY_ID,
      ),
    ].map(([, id]) => id),
  }));

/** Each sorting-layer lookup outside `excluded`, with where and its target. */
export const lookups = (texts, excluded) =>
  [...texts]
    .filter(([path]) => path.endsWith('.neo') && !path.startsWith(excluded))
    .flatMap(([path, text]) =>
      [...text.matchAll(LOOKUP)].map((match) => ({
        at: `${path}:${lineOf(text, match.index)}`,
        target: match[1],
      })),
    );

/** Each way `texts` break the record's sorting-layer form. */
export const sortingLayerRefusals = (record, texts) => {
  const refusals = [];
  const { classDefault, rootEntries } = record;
  const defaults = restatements(
    texts.get(classDefault.path) ?? '',
    classDefault.path,
  );
  const held = defaults.map((d) => d.entries);
  if (!isDeepStrictEqual(held, [classDefault.entries]))
    refusals.push(
      `the class default ${classDefault.path} holds ${held.map((e) => `[${e.join(', ')}]`).join(', ') || 'no SortingLayers'}, not [${classDefault.entries.join(', ')}]`,
    );
  const roots = restatements(texts.get('Root.neo') ?? '', 'Root.neo');
  if (roots.length !== 1)
    refusals.push(
      `the root value restates SortingLayers ${roots.length} times, not once`,
    );
  else if (!isDeepStrictEqual(roots[0].entries, rootEntries))
    refusals.push(
      `the root's SortingLayers (Root.neo:${roots[0].line}) holds [${roots[0].entries.join(', ')}], not [${rootEntries.join(', ')}]`,
    );
  const rootHolds = new Set(roots.flatMap((r) => r.entries));
  const found = lookups(texts, record.lookups.excluded);
  if (found.length === 0)
    refusals.push(`no sorting-layer lookup outside ${record.lookups.excluded}`);
  for (const { at, target } of found)
    if (!rootHolds.has(target))
      refusals.push(
        `${at} names sorting layer ${target}, which root.Assets.SortingLayers does not hold`,
      );
  return refusals;
};

/**
 * Refusals unless the record's root entry restores the text T627's record
 * removed, at the place it removed it, with the class default's entry id
 * replaced by the root's.
 */
export const restoredRefusals = (record, t627Record) => {
  const restoring = record.entries.filter((e) => e.kind === 'root-entry');
  const { entry, edit: index } = restoring[0]?.source.t627 ?? {};
  const removal = t627Record.entries.find((e) => e.kind === entry);
  const removed = removal?.edits[index];
  if (removed === undefined || restoring.length !== 1)
    return [`the record restores no one T627 ${entry} edit`];
  const [restore] = restoring[0].edits;
  const [from] = record.classDefault.entries;
  const [to] = record.rootEntries;
  return restoring[0].path !== removal.path ||
    restoring[0].edits.length !== 1 ||
    restore.line !== removed.line ||
    restore.column !== removed.column ||
    restore.old !== '' ||
    removed.new !== '' ||
    removed.old.split(from).length !== 2 ||
    restore.new !== removed.old.replace(from, to)
    ? [
        `the root entry is not T627's removed text at ${removal.path}:${removed.line}:${removed.column} with ${from} as ${to}`,
      ]
    : [];
};

/**
 * Judges the record's root entry against T627's record, `commit` against
 * `record` laid on `base` as T627's `verify` does, and the result's
 * sorting-layer form. Throws every refusal joined by "; " (T627's first
 * failure is one); returns the reproduced folder's summary.
 */
export const verify = (inputs) => {
  const refusals = restoredRefusals(inputs.record, inputs.t627Record);
  let summary;
  try {
    summary = verifyT627(inputs);
  } catch (error) {
    refusals.push(error.message);
  }
  const { texts, edited } = lay(inputs);
  refusals.push(
    ...sortingLayerRefusals(inputs.record, new Map([...texts, ...edited])),
  );
  if (refusals.length > 0) throw new Error(refusals.join('; '));
  const found = lookups(edited, inputs.record.lookups.excluded);
  return { ...summary, lookups: found.map(({ at }) => at) };
};

/** T627's replay passes on the base commit and reproduces its tree. */
export const verifyBase = (record) => {
  const t627 = loadT627(record.base.commit);
  const t625 = verifyT627Base(t627.record);
  const summary = verifyT627(t627);
  if (summary.tree !== record.base.tree)
    throw new Error(`T627's replay reproduces ${summary.tree}, not the base`);
  return { ...summary, commit: record.base.commit, t625: t625.tree };
};

/** The record, T627's record at the base and Git's views of the base and `rev`. */
export const load = (rev) => {
  const record = JSON.parse(readFileSync(RECORD, 'utf8'));
  const t627Record = JSON.parse(
    git(['show', `${record.base.commit}:${record.base.record}`]).toString(),
  );
  const base = listing(record.base.commit);
  const commit = listing(rev);
  const bytes = blobs(
    [...base]
      .filter(([path]) => path.startsWith(`${record.base.path}/`))
      .map(([, { oid }]) => oid),
  );
  return { record, t627Record, base, commit, read: (oid) => bytes.get(oid) };
};

if (import.meta.filename === resolve(process.argv[1] ?? '')) {
  const { values } = parseArgs({
    options: { commit: { type: 'string', default: 'HEAD' } },
  });
  try {
    const inputs = load(values.commit);
    const t627 = verifyBase(inputs.record);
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
          t627,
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
