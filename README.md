# NeoCompose

A Unity C# package — `com.ryanbliss.neocompose`.

## Repository layout

```
src/
  IDE/                    IDE projects kept outside Unity 7 package imports
  NeoComposeUnity/        Unity package (Runtime + Editor + Tests)
samples/
  HelloWorld/             Unity 7000.0.0b1 project consuming the package
                          via a local file: dependency
    neo/                  format-4 Neo Compose workspace for the sample
```

The package source lives entirely under `src/NeoComposeUnity/` (Runtime
scripts, Editor scripts, and Unity Test Framework tests) — there's no
separate raw-.NET library or precompiled `.dll`.

## Setup

1. Open `samples/HelloWorld/` in Unity 7000.0.0b1.
2. The `com.ryanbliss.neocompose` package is referenced via a local path
   in `Packages/manifest.json`, so edits in `src/NeoComposeUnity/` are
   picked up live.

The Hello World project also serves as the downstream format-4 authoring
sample. Its tracked `.neo` source lives in `samples/HelloWorld/neo/`; see the
[sample README](./samples/HelloWorld/README.md#the-neo-workspace) for the
authoring and synchronization workflow.

## Loading during a scene transition

Games can keep their loading screen updating while constructor defaults replay:

```csharp
var game = await HelloWorldNeo.Load(
    synchronizer,
    cancellationToken: destroyCancellationToken);
```

Call this from the Unity main thread. Replay yields between completed steps after
an 8 ms work budget; individual constructors remain atomic, so this is not a hard
frame-time cap. The returned client is fully initialized. Cancellation disposes
the partial client and throws `OperationCanceledException`.

Keep the loading scene visible until world rendering completes, then dispose the client
when its owning game session ends.

## Importing save JSON with listeners

Load imported JSON through `NeoClient` so the client can resolve each listener's
owner and receiver against the project's value graph:

```csharp
var synchronizer = store.Open(saveId);
await synchronizer.LoadSaveContentAsync();
using var client = new NeoClient(synchronizer, importedJson);
await client.CommitAsync(forceCapture: true);
```

`forceCapture` captures the imported state even when it matches the client's
loaded baseline. An unchanged server state remains a no-op, and conflict checks
still apply. Ordinary commits keep their existing behavior.

Listener ownership paths travel with the request and are regenerated from the
loaded graph; they are not stored in save JSON. Passing JSON directly to
`CommitSaveContentAsync` cannot supply these paths, so adding listeners through
that content-only API is rejected. Removing existing listeners needs no path.

## Tile and object placements

A tile placement is a generated `NeoTile` value. Its `Cell` is writable;
`Name`, `Sprite`, and `SmartTile` come from readonly NeoScript declarations.
The renderer reuses one Unity tile asset per class.

On a writable grid, use the generated classes directly:

```csharp
var tile = saveContent.Background.GetTile<NeoTile>(cell);
bool converted = tile != null && tile.TryConvert<GlassFloorTile>();
var placed = saveContent.Background.TrySet<GlassFloorTile>(cell);

var marker = new PlayerSpawnObject();
var spawned = saveContent.Objects.TrySpawn(cell, marker);
```

`TryConvert<T>()` preserves the placement row ID, its container, and `Cell`.
`TryConvert(target)` selects the target's runtime class without copying its
fields. A successful `TrySpawn` adopts the supplied object's identity. Clone
an existing owned object explicitly before placing another copy.

Cloning an evaluated instance copies its resolved defaults and stored overrides
without running its constructors again. Mutable children remain independent,
and computed defaults retain their dependencies. Identity-seeded random defaults
still evaluate under the copy's new identity so they agree with save/reload.
Computed immutable defaults remain absent from save data; the export format is unchanged.

Loading performs format checks and resolves the schema. Whole-project contract
checks run in the SDK test harness, rather than on each game load. Runtime writes
still enforce ownership, type shape, and placement constraints where they occur.

Object `PlacementTiles` contains only `NeoPlacementTile` values. This standalone
footprint type retains its own `Cell` member. It does not inherit rendering
properties or tile conversion from `NeoTile`.

The SDK wires the system native grid methods automatically. Generated clients
can call `Cell`, `GetObjects`, and `GetTile` without registering native handlers.

Layer links expose `TrySpawn(cell, obj)` or `TrySet(cell, tile)`, enumeration,
`Count`, `Contains`, `IndexOf`, `Remove`, `RemoveAt`, and `Clear`. Their backing
`Objects` and `Tiles` lists are protected. Concrete generated methods accept
`I{Name}CompatibleObject` or `I{Name}CompatibleTile`, matching the target layer.

Cells use owning-grid coordinates when attached, and link-local coordinates
when detached. Attached validation includes sibling links in the actual grid;
insertion goes into the called link. Failed placement leaves the candidate and
link unchanged. `TrySet` replaces only the called link's tile at that cell.

Regenerate project output with the matching Compose update. Tile APIs have
been renamed from `TrySetTile`, `TryConvertTile`, `TryResetTile`, and `TryRemoveTile` to
`TrySet`, `TryConvert`, `TryReset`, and `TryRemove`. Generated APIs return the schema's
`NeoPlacementResult`; low-level SDK methods return `NeoPlacementOutcome`.
Both expose `Ok`, `ErrorCode`, and `Message`.
The flattened `Content` queries return generated tile and object values;
the public `NeoResolvedTileInstance` and `NeoResolvedObjectInstance` snapshots
are removed.

Use generated `ToVariant` methods to apply real variants of an object's class.
The old `TrySwapVariant` APIs and class/value spawn overloads are removed.
Replacing an object with another class requires removing the old placement
and spawning a new object. Tile conversion changes the existing row's class.

## Runtime performance

[Inventory runtime measurements](docs/verification/inventory-runtime-performance.md)
document the real-game scenario, before/after frame and allocation samples,
causes addressed, and remaining equipment-change cost.

## Tests

- **Compilation preflight** — before opening the sample, verify that its
  generated code and local package compile together:

  ```bash
  UNITY_EDITOR=/path/to/Unity scripts/verify-unity-compile.sh
  ```

- **Package tests** — open the sample in Unity, then **Window → General →
  Test Runner**. The package's `NeoCompose.Unity.Tests` assembly shows up
  alongside the sample's `Tests` assembly.
- **Sample tests** — same Test Runner window; the `Tests`
  assembly demonstrates how a downstream project consumes + tests against
  the package.

Neowyn integration tests are excluded by default. To opt in, add
`NEO_COMPOSE_NEOWYN_TESTS` to **Player Settings → Other Settings → Scripting
Define Symbols** for the active target, then run the tests normally. This enables
the captured Neowyn export regression in the package and the game-dependent
probes in `scripts/performance/` when copied into an isolated Neowyn project.
Remove the symbol to return to the default SDK suite. Small synthetic SDK
regressions remain enabled.

## License

MIT. See [LICENSE](./LICENSE).

### Dictionary and set APIs

Regenerate your C# and project export together. A nullable collection field
returns null until populated. Writable nullable fields accept a compatible
collection or null. Required collections keep their existing wrappers.

```csharp
using System.Collections.Generic;

// counts is a NeoDictionary<int, int> and seen is a NeoSet<int>.
var view = counts.AsReadOnly();
if (counts.TryAdd(7, 1) && view.TryGetValue(7, out var count))
    seen.Add(count);
if (counts.Remove(7, out var previous))
    seen.Remove(previous);
```

Dictionary lookups preserve each key's type and use the dictionary's comparer.
`TryGetValue` distinguishes a miss from a stored null. Sets support
`TryGetValue` to recover the actual stored element, `RemoveWhere`, `CopyTo`,
set operations and membership comparisons. A live `AsReadOnly()` view sees
later writes. `INeoReadOnlySet<T>` exposes the same queries across profiles
and implements `IReadOnlySet<T>` where the .NET profile supplies it.

### NeoScript sequences

Generated `IEnumerable<T>` and `IEnumerator<T>` signatures use
`System.Collections.Generic`. Runtime generators stay lazy across the C#
boundary. Each enumeration has its own cursor; `Dispose()` runs entered
NeoScript `finally` blocks and `Reset()` throws `NotSupportedException`.

```csharp
foreach (var neighbor in world.Neighbors(cell))
{
    if (CanVisit(neighbor)) break;
}
```

Passing a C# enumerable to a generated sequence parameter does not materialize
it. In NeoScript, a concrete dictionary enumerates values. Dictionary
interfaces enumerate key-value pairs. Adding a key or set element invalidates
an active NeoScript cursor on its next advance. Removed entries are skipped,
and an overwrite is visible before the cursor reaches that key.
Keep a cursor within its owning project client's lifetime. Store lists
explicitly. Cursor interface members cannot have a storage target.

This version accepts Unity export schema 46. Regenerate exports with the matching
Neo Compose CLI before upgrading the SDK.

The nested palette reference regression uses a CLI-generated export in
`src/NeoComposeUnity/Tests/nested-color-export.json`. Regenerate it from the web
repository with `NEO_NESTED_COLOR_EXPORT=<absolute SDK Tests path>/nested-color-export.json npx vitest run --project unit cli/src/commands/nested-color-reference.test.ts`, then run
`unity test samples/HelloWorld --mode EditMode --filter NestedColorReferenceTests`.
The test compares exported reference identity and color with direct nested-default
access on cold and warm reads and fresh client loads.

Getter memoization retains constructed Session entries in lists, dictionaries,
sets, tuples, and nested containers, including `Dictionary.Values` results. Unchanged dependencies reuse the same entry objects;
a dependency change rebuilds once for subscribers and subsequent readers. The
cache keeps these objects in Session. Assigning a shared constructed result into
stored ownership copies it, and existing holders may continue using an older
result after invalidation. Disposing the client clears its getter memo.
