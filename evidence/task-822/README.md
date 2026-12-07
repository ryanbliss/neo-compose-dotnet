# T822 evidence

Each directory holds one run of the neo-graph-object-db Unity runner
(`scripts/unity-csharp/main.mjs` at `4f666282`) in worktree mode over this
tree at base `b185ddf3` with the task's two changed files in the working
tree, Unity 6000.6.9f1, run normally and not under the exclusive lock (load
averages 21 to 174 during the runs). `result.json` is the runner's record;
`test-results.xml` is Unity's, kept for the filtered and control runs.

| Directory                              | Command (after `main.mjs --worktree . --project samples/HelloWorld`)                                                                                                                                                                       | Outcome                                                                                                               |
| -------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------- |
| `filtered/`                            | `--tests EditMode --test-filter 'NeoCompose.Tests.NeoPostSynchronizeRunProjectTests\|NeoCompose.Tests.NeoPostSynchronizeTaskCoordinatorTests\|NeoCompose.Tests.NeoPostSynchronizeGeneratedArtifactFixtureTests\|NeoCompose.Tests.NeoComposeEditorTests'` | clean, 67 of 67 passed (T785's 65 and the two new tests)                                                              |
| `control-parse-on-caller-thread/`      | `--tests EditMode --test-filter NeoCompose.Tests.NeoPostSynchronizeRunProjectTests`, with `fault.diff`: the awaited read calls the parse on the caller's thread                                                                            | 1 of 6 fails: the thread test (`The parse did not run on a thread-pool thread.`)                                      |
| `control-token-unchecked-after-parse/` | same, with `fault.diff`: the awaited read does not check the token after the parse                                                                                                                                                        | 1 of 6 fails: the cancellation test (`A load followed a cancelled parse. Expected: 0 But was: 1`)                     |
| `full/`                                | `--tests EditMode`                                                                                                                                                                                                                         | clean: 5680 tests, 5667 passed, 0 failed, 13 skipped (the suite's explicit measurement tests), 425 s                  |
| `qualification/`                       | (none: the configured qualification compile)                                                                                                                                                                                               | clean, 0 compiler errors, all three HelloWorld assemblies built (a first attempt was refused: a package fetch timed out) |

Each control was a scratch edit applied with `patch -p1` and restored after
its run (the file compared byte for byte with its saved copy); the full and
qualification runs were made after both were restored. The full run's
`test-results.xml` is not kept.
