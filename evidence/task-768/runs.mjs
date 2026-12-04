#!/usr/bin/env node
// T768's four test runs, judged by name.
//
//   node evidence/task-768/runs.mjs extract <test-results.xml> <tests.tsv>
//   node evidence/task-768/runs.mjs
//
// `extract` writes one line per test case of an NUnit 3 results file, as
// Unity's test framework writes it: `assembly<TAB>fullname<TAB>result`,
// sorted, the assembly being its nearest suite named `<assembly>.dll`
// without `.dll` (an Assembly suite, or the SetUpFixture suite Unity
// writes in its place for an assembly with a global setup fixture).
//
// With no arguments it reads runs/<base|after>-<editmode|playmode>/
// (result.json, the runner's record, and tests.tsv, extracted from that
// run's results file) and passes when, for each platform:
//
// - every run is clean, on the record's base head, and its tests.tsv
//   holds the counts its result.json records;
// - the after run's tests are, by name, the base run's less the record's
//   plugin assembly's and its deleted tests, plus its added tests;
// - no test that passed at base does otherwise after (a test failing in
//   both is listed, not refused);
// - no run's lockChanges names a recorded Convex package, and the after
//   run's lockChanges equal the base run's.
import { readFileSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { isDeepStrictEqual } from 'node:util';

const HERE = import.meta.dirname;
const PLATFORMS = ['EditMode', 'PlayMode'];

const attribute = (tag, name) =>
  new RegExp(`\\s${name}="([^"]*)"`).exec(tag)?.[1];

const unescape = (text) =>
  text
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&');

/** The test cases of an NUnit 3 results file, as sorted tsv lines. */
export const extract = (xml) => {
  const suites = [];
  const lines = [];
  for (const [tag] of xml.matchAll(/<\/?test-(?:suite|case)\b[^>]*>/g)) {
    if (tag.startsWith('</test-suite')) suites.pop();
    else if (tag.startsWith('<test-suite')) {
      const name = attribute(tag, 'name') ?? '';
      const assembly = name.endsWith('.dll')
        ? name.slice(0, -'.dll'.length)
        : suites.at(-1);
      if (!tag.endsWith('/>')) suites.push(assembly);
    } else if (tag.startsWith('<test-case'))
      lines.push(
        [
          suites.at(-1),
          unescape(attribute(tag, 'fullname')),
          attribute(tag, 'result'),
        ].join('\t'),
      );
  }
  return lines.sort();
};

const read = (run) => {
  const directory = resolve(HERE, 'runs', run);
  const result = JSON.parse(readFileSync(`${directory}/result.json`, 'utf8'));
  const tests = new Map(
    readFileSync(`${directory}/tests.tsv`, 'utf8')
      .split('\n')
      .filter((line) => line !== '')
      .map((line) => {
        const [assembly, name, outcome] = line.split('\t');
        return [name, { assembly, outcome }];
      }),
  );
  return { result, tests };
};

/** Every refusal of the four runs against `record`. */
export const judge = (record) => {
  const refusals = [];
  const { pluginAssembly, deleted, added } = record.tests;
  const packages = ['com.ryanbliss.neocompose.convex', 'com.ryanbliss.convex-dotnet-unity'];
  const report = {};
  for (const platform of PLATFORMS) {
    const runs = Object.fromEntries(
      ['base', 'after'].map((side) => [
        side,
        read(`${side}-${platform.toLowerCase()}`),
      ]),
    );
    for (const [side, { result, tests }] of Object.entries(runs)) {
      const name = `${side} ${platform}`;
      if (result.outcome !== 'clean') refusals.push(`${name} is ${result.outcome}`);
      if (result.worktree.head !== record.base.commit)
        refusals.push(`${name} ran on ${result.worktree.head}`);
      if (result.tests.platform !== platform)
        refusals.push(`${name} ran ${result.tests.platform}`);
      const count = (outcome) =>
        [...tests.values()].filter((test) => test.outcome === outcome).length;
      const counts = {
        total: tests.size,
        passed: count('Passed'),
        failed: count('Failed'),
        skipped: count('Skipped'),
      };
      for (const [key, value] of Object.entries(counts))
        if (result.tests[key] !== value)
          refusals.push(`${name}'s tests.tsv has ${value} ${key}, its result.json ${result.tests[key]}`);
      for (const change of result.lockChanges ?? [])
        if (packages.some((pkg) => JSON.stringify(change).includes(pkg)))
          refusals.push(`${name}'s lockChanges name a Convex package: ${JSON.stringify(change)}`);
    }
    if (!isDeepStrictEqual(runs.after.result.lockChanges, runs.base.result.lockChanges))
      refusals.push(`after ${platform}'s lockChanges are not the base run's`);
    const base = runs.base.tests;
    const after = runs.after.tests;
    const expected = new Set(
      [...base]
        .filter(([name, { assembly }]) => assembly !== pluginAssembly && !deleted.includes(name))
        .map(([name]) => name),
    );
    if (platform === 'EditMode') for (const name of added) expected.add(name);
    for (const name of after.keys())
      if (!expected.has(name)) refusals.push(`after ${platform} ran ${name}, not expected`);
    for (const name of expected)
      if (!after.has(name)) refusals.push(`after ${platform} lacks ${name}`);
    const failingInBoth = [];
    for (const [name, { outcome }] of after) {
      const before = base.get(name)?.outcome;
      if (before === 'Passed' && outcome !== 'Passed')
        refusals.push(`${name} passed at base, ${outcome} after`);
      if (before === 'Failed' && outcome === 'Failed') failingInBoth.push(name);
      if (added.includes(name) && outcome !== 'Passed')
        refusals.push(`the added ${name} is ${outcome}`);
    }
    for (const name of deleted)
      if (platform === 'EditMode' && !base.has(name))
        refusals.push(`the deleted ${name} did not run at base`);
    report[platform] = {
      base: base.size,
      after: after.size,
      pluginAssembly: [...base.values()].filter(({ assembly }) => assembly === pluginAssembly).length,
      deleted: [...base.keys()].filter((name) => deleted.includes(name)).length,
      added: [...after.keys()].filter((name) => added.includes(name)).length,
      failingInBoth,
    };
  }
  return { refusals, report };
};

const [mode, ...rest] = process.argv.slice(2);
if (mode === 'extract') {
  const [from, to] = rest;
  writeFileSync(to, `${extract(readFileSync(from, 'utf8')).join('\n')}\n`);
} else if (mode === undefined) {
  const record = JSON.parse(readFileSync(resolve(HERE, 'record.json'), 'utf8'));
  const { refusals, report } = judge(record);
  console.log(JSON.stringify(report, null, 2));
  if (refusals.length > 0) {
    console.error(`runs refuse: ${refusals.join('\n')}`);
    process.exitCode = 1;
  }
} else {
  console.error('usage: runs.mjs [extract <test-results.xml> <tests.tsv>]');
  process.exitCode = 2;
}
