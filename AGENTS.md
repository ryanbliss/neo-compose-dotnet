<!-- BEGIN:code-style -->

NeoCompose is a Unity 6 C# package. Package source in `/src/NeoComposeUnity` (Runtime, Editor, and Tests folders), and a local-path-referenced sample in `/samples/HelloWorld`. There is no raw .NET library — the package ships scripts directly, no precompiled `.dll`.

<!-- END:project-info -->

<!-- BEGIN:code-style -->

- Avoid changes that reduce existing reuse across shared schemas, contracts, or utilities unless explicitly requested.
- When simplifying outputs or logic, prefer preserving shared abstractions and references over duplicating equivalent inline structures.

<!-- END:code-style -->

<!-- BEGIN:testing -->

- Test your changes. Fix root causes of failures, even if not yours.
- Tests live in `src/NeoComposeUnity/Tests/` (package) and `samples/HelloWorld/Assets/Tests/` (sample). Both run from the sample's Unity Test Runner. `dotnet build` doesn't work due to Unity dependencies.
- Run the fixtures that cover your change in one call from `samples/HelloWorld`: `unity test --filter "FixtureA;FixtureB"`. Each call spends ~30 s starting the editor. With Unity open (e.g., after `unity open`), use MCP `run_tests` with `test_names`.
- Fixture names miss regressions: nearly every test runs the core client. If you change `src/NeoComposeUnity/Runtime/` or `Editor/`, run the full suite once before marking the PR ready. Otherwise don't run it unless asked.
- Full suite, from `samples/HelloWorld`: `unity test -o editmode-results.xml`, then `unity test --mode PlayMode -o playmode-results.xml`. EditMode takes ~25 min and peaks near 8 GB, so run one Unity editor at a time.
- Parity fixtures open clients from `NeoTestExport.ReadShared(path)`, which parses each export once per run. A test that edits the schema or its members parses its own copy with `NeoTestExport.Read`.
- List the tests you ran in your PR.
- `unity help` for commands.

<!-- END:testing -->

<!-- BEGIN:agent-rigs -->

## Isolated agent rigs

Never edit this canonical checkout (unless contributer says otherwise).
Run `scripts/agent-setup` before editing and work only in the `neo-compose-dotnet`
worktree it reports. It is the same rig as `npm run agent:setup -- --source neo-compose-dotnet`
from the Neo workspace.

Each rig owns its Convex deployment, seed, ports, browser context, and Neo CLI
credential namespace. Never target personal dev or production, never reuse
another rig's or your default browser/CLI state, and never run raw Convex
deploy/dev commands.

The sample consumes the rig through the gitignored `.neo-rig` pointer at the
worktree root (or `NEO_COMPOSE_RIG_MANIFEST`, which must agree with it): the
editor overlays the rig manifest onto a `DontSave` clone of the committed
`NeoComposeConfig` asset. Binding a rig must change no tracked config or
generated output — never patch the committed asset to reach a rig.

Headless rig entry points run in batchmode WITHOUT `-quit`; each exits the
editor itself and logs `end: success` or `end: failed`:

- `-executeMethod NeoCompose.Unity.Editor.NeoComposeBatchLogin.Run` — device
  authorization against the rig origin, logging the verification URL and user
  code under `[NeoComposeBatchLogin]` for external approval.
- `-executeMethod NeoCompose.Unity.Editor.NeoComposeBatchSync.Run` — headless
  ingest of a `neo export`, logging `[NeoComposeBatchSync]`. Fails when there
  is no export to ingest.
- `scripts/agent-unity-smoke.sh` runs the rig's `agent:cli -- pull`, then
  `agent:cli -- export --unity-project samples/HelloWorld`, then the batch
  ingest, against the rig app (start it with `npm run agent:dev` in the rig's
  neo-compose worktree), and fails when the sync dirtied tracked sample output.

Adhere to rules & guidelines in the `agent-workspace-rigs` skill as needed.

<!-- END:agent-rigs -->

<!-- BEGIN:git -->

Use worktrees. Always finish by posting a PR. Attach code snippets of SDK API changes. Ensure `gh` is escalated outside sandbox.

<!-- END:git -->

## C# formatting

Use the repository `.editorconfig`. Run `./scripts/format-csharp.sh` after C#
edits and `./scripts/format-csharp.sh --verify-no-changes` before finishing.
Do not compress blocks or multiple statements onto one line.
