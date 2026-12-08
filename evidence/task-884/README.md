# T884 evidence

Each directory holds one run of the neo-graph-object-db Unity runner
(`scripts/unity-csharp/main.mjs` at `fb73c11f`) in worktree mode over this
tree at base `f53c2666` with the task's files staged, Unity 6000.6.9f1, run
normally and not under the exclusive lock. `result.json` is the runner's
record; `test-results.xml` is Unity's, kept for the filtered runs because it
holds each test's output lines (`<file>: <n> cases run, <n> in the file, …,
<n> listed as differences`). The report is `docs/evidence/task-884/report.md`
in neo-graph-object-db.

| Directory                          | Command (after `main.mjs --worktree . --project samples/HelloWorld`)                                                                               | Outcome                                                                                                                       |
| ---------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------- |
| `first/`                           | `--tests EditMode --test-filter NeoCompose.Tests.NeoVectorParityTests`, before any new difference was listed                                       | 4 of 12 failed: the unlisted differences, and member-chain fields neither chain entry resolves (since named, not compared)    |
| `filtered/`                        | the same filter                                                                                                                                    | clean, 12 of 12 passed                                                                                                        |
| `control-1-byte/`                  | same, one byte of `NeoVectors/member-chain.json` changed (the second line's first indent space made a tab)                                         | only `EachVendoredFileHasItsRecordedDigest` fails                                                                             |
| `control-2-listed-removed/`        | same, `empty id` (`variable-token.json`) removed from `NeoVectors/differences.json`                                                                | only `VariableTokensReadAsNeoDialogueTextInterpolatorShowsThem` fails `[empty id]`                                            |
| `control-3-agreeing-listed/`       | same, `contract: Writable under User` (`storage-placement.json`, an agreeing case) added to `NeoVectors/differences.json`                          | only `StoragePlacementAgreesWithTheOwnershipRules` fails `[contract: Writable under User] is listed … but now agrees`          |
| `control-4-answer-changed/`        | same, `contract: Writable under User`'s `placed` made `Session` in `NeoVectors/storage-placement.json`, digest updated                             | only `StoragePlacementAgreesWithTheOwnershipRules` fails `[contract: Writable under User] expected 'Session', … 'User'`        |
| `control-4b-chain-answer-changed/` | same, `pin: Ore.Value`'s stated `requirement` made 0 in `NeoVectors/member-chain.json`, digest updated                                             | only `MemberChainsAgreeWithNeoMemberShapeResolution` fails `[pin: Ore.Value]`                                                 |
| `control-5-kind-added/`            | same, a case `contract: member kind Widget` (ordinal 31) added to `NeoVectors/export-tables.json`, digest updated                                  | only `ExportTablesAgreeWithTheSdkEnums` fails `[contract: member kind Widget] … 'Widget is unnamed; 31 is unnamed'`            |
| `control-5b-ordinal-moved/`        | same, `contract: member kind Tuple`'s ordinal made 31 in `NeoVectors/export-tables.json`, digest updated                                           | only `ExportTablesAgreeWithTheSdkEnums` fails `[contract: member kind Tuple] … 'Tuple is 30; 31 is unnamed'`                  |
| `unfiltered/`                      | `--tests EditMode`                                                                                                                                 | clean: 5686 tests, 5673 passed, 0 failed, 13 skipped                                                                          |
| `qualification/`                   | (none: the configured qualification compile)                                                                                                       | clean, 0 compiler errors                                                                                                      |

Every control was a scratch edit restored from a saved copy after its run;
`git diff` against the index was empty after each. Controls 4b and 5b are
beyond the card's five. A first attempt at control 4 did not apply its edit
(the edit script failed to load) and ran as a clean repeat of the filtered
run; it was not kept. The unfiltered run's 4.4 MB `test-results.xml` is not
kept.
