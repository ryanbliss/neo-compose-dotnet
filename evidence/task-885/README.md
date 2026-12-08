# T885 evidence

Each directory holds one run of the neo-graph-object-db Unity runner
(`scripts/unity-csharp/main.mjs` at `6ce39f94`) in worktree mode over this
tree at base `21cbf665` with the task's files staged, Unity 6000.6.9f1, run
normally and not under the exclusive lock. `result.json` is the runner's
record; `test-results.xml` is Unity's, kept for the filtered runs because it
holds each test's output lines (`<file>: <n> cases run, <n> in the file, …,
<n> listed as differences`, and the SDK's answer to each of `text.json`'s
six midpoint Parse cases). The report is `docs/evidence/task-885/report.md`
in neo-graph-object-db.

| Directory                  | Command (after `main.mjs --worktree . --project samples/HelloWorld`)                                                | Outcome                                                                                                                                                       |
| -------------------------- | ------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `first/`                   | `--tests EditMode --test-filter NeoCompose.Tests.NeoVectorParityTests`, before any new difference was listed        | 4 of 19 failed: the 7 expected differences, the 2^53 boundary read as a number (a harness limit, since fixed) and a catch of a class the base document lacked |
| `filtered/`                | the same filter                                                                                                     | clean, 19 of 19 passed                                                                                                                                        |
| `control-byte/`            | same, one byte of `NeoVectors/construction-order.json` changed (the second line's first indent space made a tab)    | only `EachVendoredFileHasItsRecordedDigest` fails                                                                                                             |
| `control-listed-removed/`  | same, `pin: IntNegateZeroSign` (`arithmetic.json`) removed from `NeoVectors/differences.json`                       | only `ArithmeticAgreesWithTheEvaluator` fails `[pin: IntNegateZeroSign]`                                                                                      |
| `control-agreeing-listed/` | same, `upstream: shiftLeft 0 by 0` (`bitwise.json`, an agreeing case) added to `NeoVectors/differences.json`        | only `BitwiseAgreesWithTheEvaluator` fails `[upstream: shiftLeft 0 by 0] is listed as a difference but now agrees`                                            |
| `control-answer-changed/`  | same, `upstream: shiftLeft 0 by 0`'s `int` made 1 in `NeoVectors/bitwise.json`, digest updated                      | only `BitwiseAgreesWithTheEvaluator` fails `[upstream: shiftLeft 0 by 0] expected 'int 1', the SDK answers 'int 0'`                                           |
| `control-field-changed/`   | same, `pin: BoxBodyTaken`'s expected field `Bar` made `BAZ` in `NeoVectors/construction-order.json`, digest updated | only `ConstructionOrderAgreesWithTheEvaluator` fails `[pin: BoxBodyTaken]`, the SDK answering `fields {Bar: text "BAR", Count: int 1}`                        |
| `unfiltered/`              | `--tests EditMode`                                                                                                  | clean: 5693 tests, 5680 passed, 0 failed, 13 skipped                                                                                                          |
| `qualification/`           | (none: the configured qualification compile)                                                                        | clean, 0 compiler errors                                                                                                                                      |

Every control was a scratch edit restored from a saved copy after its run;
`git diff` against the index was empty after each, and every run reported
`worktreeChanges: []`. The unfiltered run's `test-results.xml` (several MB)
is not kept.
