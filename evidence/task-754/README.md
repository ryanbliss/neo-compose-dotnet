# T754 evidence

Each directory holds one run of the neo-graph-object-db Unity runner
(`scripts/unity-csharp/main.mjs` at `3f6e6303`) in worktree mode over this
tree at base `fbb2b58b` with the task's files staged, Unity 6000.6.9f1, run
normally and not under the exclusive lock. `result.json` is the runner's
record; `test-results.xml` is Unity's, kept for the filtered runs because it
holds each test's output line (`<file>: <n> cases run, <n> in the file, <n>
listed as differences`).

| Directory                    | Command (after `main.mjs --worktree . --project samples/HelloWorld`)                         | Outcome                                                         |
| ---------------------------- | --------------------------------------------------------------------------------------------- | --------------------------------------------------------------- |
| `filtered/`                  | `--tests EditMode --test-filter NeoCompose.Tests.NeoVectorParityTests`                         | clean, 6 of 6 passed                                            |
| `control-1-byte/`            | same, one byte of `NeoVectors/decimal-text.json` changed                                        | only `EachVendoredFileHasItsRecordedDigest` fails               |
| `control-2-listed-removed/`  | same, `trailing line feed` removed from `NeoVectors/differences.json`                           | `DecimalTextAgreesWithGetViolation` fails `[trailing line feed]` |
| `control-3-agreeing-listed/` | same, `zero` (an agreeing case) added to `NeoVectors/differences.json`                          | `DecimalTextAgreesWithGetViolation` fails `[zero]`              |
| `control-4-answer-changed/`  | same, `pin: seed 17`'s first result 39862 → 39863 in `NeoVectors/random.json`, digest updated   | only `RandomAgreesWithNeoRandom` fails `[pin: seed 17]`         |
| `unfiltered/`                | `--tests EditMode`                                                                            | clean: 5662 tests, 5649 passed, 0 failed, 13 skipped            |
| `qualification/`             | (none: the configured qualification compile)                                                  | clean, 0 compiler errors                                        |

Every control was a scratch edit restored from a saved copy after its run.
The unfiltered run's 4.4 MB `test-results.xml` is not kept.
