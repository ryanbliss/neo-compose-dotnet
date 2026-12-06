# T785 evidence

Each directory holds one run of the neo-graph-object-db Unity runner
(`scripts/unity-csharp/main.mjs` at `2a2a0153`) in worktree mode over this
tree at base `e56ef3d1` with the task's files in the index (new files added
with intent to add), Unity 6000.6.9f1, run normally and not under the
exclusive lock. `result.json` is the runner's record; `test-results.xml` is
Unity's, kept for the filtered and control runs.

| Directory                          | Command (after `main.mjs --worktree . --project samples/HelloWorld`)                                                                                                                                                                       | Outcome                                                                                                                                                  |
| ---------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `filtered/`                        | `--tests EditMode --test-filter 'NeoCompose.Tests.NeoPostSynchronizeRunProjectTests\|NeoCompose.Tests.NeoPostSynchronizeTaskCoordinatorTests\|NeoCompose.Tests.NeoPostSynchronizeGeneratedArtifactFixtureTests\|NeoCompose.Tests.NeoComposeEditorTests'` | clean, 65 of 65 passed                                                                                                                                   |
| `control-dispose-before-dispatch/` | `--tests EditMode --test-filter NeoCompose.Tests.NeoPostSynchronizeRunProjectTests`, with `fault.diff`: the run disposes its project before the pipeline dispatches                                                                         | 3 of 4 fail: both remedy tests (`… got a disposed project`) and the cancellation test (`The task is still running`); the failed-task test passes          |
| `control-dispose-after-refresh/`   | same, with `fault.diff`: the pipeline disposes the project after the preview refresh instead of before it                                                                                                                                 | 4 of 4 fail: both remedy tests (`The run's project was still live at the preview refresh`), and the failure and cancellation tests (project not disposed) |
| `full/`                            | `--tests EditMode`                                                                                                                                                                                                                         | clean: 5666 tests, 5653 passed, 0 failed, 13 skipped (the suite's explicit measurement tests)                                                            |
| `qualification/`                   | (none: the configured qualification compile)                                                                                                                                                                                               | clean, 0 compiler errors                                                                                                                                 |

Each control was a scratch edit restored after its run; the full and
qualification runs were made after both were restored. The full run's
4.4 MB `test-results.xml` is not kept.
