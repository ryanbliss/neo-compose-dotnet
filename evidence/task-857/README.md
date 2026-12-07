# T857 evidence

Each directory holds one run of the neo-graph-object-db Unity runner
(`scripts/unity-csharp/main.mjs` at `4115ee2d`) in worktree mode over this
tree at base `99e3c9a2` with the task's files staged, Unity 6000.6.9f1, run
normally and not under the exclusive lock. `result.json` is the runner's
record; `test-results.xml` is Unity's, kept for the filtered runs because it
holds each test's output line (`<file>: <n> cases run, <n> in the file, <n>
listed as differences`). The report is
`docs/evidence/task-857/report.md` in neo-graph-object-db.

| Directory                    | Command (after `main.mjs --worktree . --project samples/HelloWorld`)                                                       | Outcome                                                                                       |
| ---------------------------- | --------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------- |
| `first/`                     | `--tests EditMode --test-filter NeoCompose.Tests.NeoVectorParityTests`, before the new differences were listed              | 2 of 8 failed: the 14 unlisted number-text differences (11 + 3), then added to `differences.json` |
| `filtered/`                  | the same filter                                                                                                             | clean, 8 of 8 passed                                                                          |
| `control-1-byte/`            | same, one byte of `NeoVectors/number-text.json` changed (the second line's first indent space made a tab)                    | only `EachVendoredFileHasItsRecordedDigest` fails                                             |
| `control-2-listed-removed/`  | same, `pin: IntE15Interpolation` removed from `NeoVectors/differences.json`                                                  | `NumberTextAgreesWithTheEvaluator` fails `[pin: IntE15Interpolation]`                         |
| `control-3-agreeing-listed/` | same, `upstream: Single empty` (an agreeing case) added to `NeoVectors/differences.json`                                     | `CollectionQueriesAgreeWithTheEvaluator` fails `[upstream: Single empty]`                     |
| `control-4-answer-changed/`  | same, `upstream: Single empty`'s error class made NeoArgumentError's in `NeoVectors/collection-queries.json`, digest updated | only `CollectionQueriesAgreeWithTheEvaluator` fails `[upstream: Single empty]`                |
| `control-4b-log-changed/`    | same, `upstream: float debug 0.1`'s log `0.1` made `0.2` in `NeoVectors/number-text.json`, digest updated                    | only `NumberTextAgreesWithTheEvaluator` fails `[upstream: float debug 0.1]`                   |
| `control-5-no-ir/`           | same, `pin: NegZeroInterpolation`'s `getter` removed from `NeoVectors/number-text.json`, digest updated                      | only `NumberTextAgreesWithTheEvaluator` fails `[pin: NegZeroInterpolation] cannot run`, 29 of 30 ran |
| `unfiltered/`                | `--tests EditMode`                                                                                                          | clean: 5682 tests, 5669 passed, 0 failed, 13 skipped                                          |
| `qualification/`             | (none: the configured qualification compile)                                                                                | clean, 0 compiler errors                                                                      |

Every control was a scratch edit restored from a saved copy after its run;
`git diff` against the index was empty after each. The unfiltered run's
4.4 MB `test-results.xml` is not kept.
