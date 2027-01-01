# Changelog

## [0.116.18] - 2026-12-31

- Load projects whose animation clips and segments compute numbers with code, such as `Duration = Timing.Steps(4)`. Playing a clip checks the numbers that its code returns.

## [0.116.17] - 2026-12-31

- An override with a narrower type no longer starts with an object of its base's type. A field `Tall Data` that overrides `Stack Data = new()` has no default unless it states one.

## [0.116.16] - 2026-12-31

- Use less temporary memory when opening saves and loading areas by avoiding duplicate copies of world and area data.

## [0.116.15] - 2026-12-31

- Reduce temporary memory use when entering areas with many constructed objects and collections.

## [0.116.14] - 2026-12-31

- Inspect visible tile positions and types with `layer.GetTileCells()`, `layer.GetTileCell(cell)` and `tile.Is<TTile>()`. Scanning a range no longer requires opening each tile value.

## [0.116.13] - 2026-12-31

- Speed up animation loading by resolving direct children through the list's ID index. Selecting a later child no longer loads the animation data of earlier siblings.

## [0.116.12] - 2026-12-31

- Reuse constructor declarations across area loads and look up nested defaults only when needed.
- Reduce allocations during area changes by waiting until a lifecycle hook reads a removed Session row to build its value node.

## [0.116.11] - 2026-12-31

- Reduce the time and memory spent ordering stored values for constructor replay when loading an area.

## [0.116.10] - 2026-12-31

- Typed grid queries skip creating NeoScript objects for placements that fail the class filter. Watched results still update when a placement changes class.

## [0.116.9] - 2026-12-31

- Reserve room for virtual defaults when opening a client to reduce large allocations on first entry to a new area.
- Reuse existing type binding views without taking the creation lock on every lookup.

## [0.116.8] - 2026-12-30

- `RenderAsync` can draw plain tile ranges from matching imported sprites without constructing each tile class on first entry. Smart tiles and explicit renderer asset databases keep their existing behavior.

## [0.116.7] - 2026-12-30

- Loading an area with Save or Session changes uses less temporary memory to order constructors and resolve their parent rows.

## [0.116.6] - 2026-12-30

- Change `MaxMillisecondsPerFrame` on the options passed to `NeoTileGridRenderer.RenderAsync` from the main thread. The new budget takes effect when rendering resumes after a frame yield, including within a tile layer.

## [0.116.5] - 2026-12-30

- NeoScript reads and writes now follow the original collection when an index, key or method argument edits it, replaces its field or moves its owner into Save.
- After removing an item from a saved list and transferring it to another list, edits through existing locals reach the transferred item and its children. This also works when the destination is in Session.

## [0.116.4] - 2026-12-30

- Opening a new world area now reuses ownership and parent indexes from loaded areas and shares temporary storage across constructor calls. Areas still load on demand.

## [0.116.3] - 2026-12-30

- Local saves and user files now replace the previous file only after the new content has been written. Keep keys to a single filename and reserve the `save-` prefix for save files.
- Regional locale names such as `pt_BR` select the right language variant. Overlapping streaming requests share a load, and mislabeled translations no longer overwrite a fallback locale.
- File and tile lookups use indexes that follow edits to the asset database. Audio preload skips non-audio files.
- Unity checks the project and version before ingest, keeps the previous asset on failed rename imports and waits for all assets before running post-sync work.
- The editor tracks workspace changes separately from project data. Builds recheck the local export stamp even when timestamps are preserved.

## [0.116.2] - 2026-12-30

- NeoScript delegates now call the receiver’s override when a base method supplies the callback.
- Changing a list through a function parameter now stops an active `foreach` or query over that list, matching the CLI.
- Generic field overrides inherit the base field’s requirement when the override omits it. Explicitly nullable overrides stay nullable.

## [0.116.1] - 2026-12-30

- Fix a NeoScript bug that could leave a missing field after moving a list entry into a new object. A held reward now survives `RemoveAt`, `TrySpawn` and save reload without a `Clone()` call.

## [0.116.0] - 2026-12-30

- Remove `NeoSaveOptions.ResolveLegacyTile` and `NeoTileSaveLocation`. Remove the callback from your game and start a fresh save if an existing save depends on a previous terrain export.
- Keep standalone tile edits tied to their authored placement. A removed tile stays out of its list across deferred calls, save reloads and garbage collection.
- Speed up repeated NeoScript `link.TrySet(cell, new Tile())` calls by updating the affected cell without rebuilding the grid index.

## [0.115.0] - 2026-12-30

- Regenerate with System 0.3.0 to use `link.ConvertAll<TFrom, TTo>()` or `link.ConvertAll<TFrom, TTo>(pattern, cell)`. Both use the link’s own Tiles storage. Layer-wide conversions now skip immutable winners and leave tiles beneath them alone. Explicit point edits can still create overlays.
- Reduce repeated point-write costs in NeoScript and C# transactions, allow gameplay conversions before rendering, and release cached row views when a client closes.

## [0.114.0] - 2026-12-30

- Use `layer.ConvertAll<TFrom, TTo>()` to change matching tiles across a layer or pass a pattern and cell to change a brush footprint. Unity batches rendering and updates subscribers for changed cells.
- Plain terrain tiles take their identity from the layer link and local cell. A replacement at that cell has the same ID, even after a rectangle splits.
- Requires a schema 49 export and System 0.2.0. Pull the migrated project with Neo CLI 0.137.0, regenerate the Unity export and start a fresh local save.

## [0.113.0] - 2026-12-30

- Tile grid bindings now match member names exactly. A class can declare both `Health` and `health` without one hiding the other.
- Regenerate Unity bindings with the matching Neo Compose CLI when adopting namespaces or case-distinct members. HelloWorld includes the regenerated bindings and runtime export for System 0.1.0.

## [0.112.0] - 2026-12-29

- Animate floats, vectors, colors and rotations between authored keys. Sprites and other discrete values hold. Unset segment keys inherit the segment ease.
- Set `NeoAnimationClip<T>.PlaybackSpeed` to a positive multiplier to retime the whole clip tree without changing its authored `FPS`.
- Child actions run once per crossed child frame. Faster children no longer skip actions and slower children no longer repeat them on parent ticks.

## [0.111.0] - 2026-12-29

- World objects have a `Rotation`, a `Vector3` of Euler degrees that works like a transform's `localEulerAngles`. Positive Z turns an object counter-clockwise. An object turns around its `Position`, and its sprite, collider, sort point and children turn with it. Grid cells, footprints and placement tiles don't turn. Animation clips can change it like any other member.
- The renderer changes a GameObject's rotation only when `Rotation` changes, so a turn made by physics or your own code stays. Turning a GameObject doesn't write to `Rotation`.
- Reading `NeoTileGridRenderer.UnityGrid` or rendering again no longer rewrites a grid cell size that hasn't changed. Each write made Unity rebuild every tilemap collider on the grid.
- `NeoAnimationClip<T>.FPS` reads a clip's authored frames per second, for example to time motion between its frames.
- Bindings generated by `@neocompose/cli` 0.133.0 or later, or by Neo Compose from the same release, need this version. Bindings from before it still compile, and their objects stay upright. Pull and regenerate them to use `Rotation`.

## [0.110.6] - 2026-12-29

- Opening a second save from a loaded project is faster. Clients of one project share the list of static members and the owner of each initializer, which each client worked out again from the same export.
- The owner of an initializer or an action in a member's default value stays correct when a value partition loads or unloads. A client that had looked up an owner before kept its old answer.
- An entry that a script adds to an empty list no longer shows up in other empty lists. This happened when the list came from C# as an empty array that had not gone through a generated method, or from an empty query source.

## [0.110.5] - 2026-12-28

- Moving an object to another tile grid is faster, most of all when it owns a lot, such as an NPC with a full inventory who walks through a door. In a benchmark, an object that owns 400 saved values moves about 7 times faster (1.14 ms to 0.15 ms), and one that owns nothing takes slightly less time than before. If a save is being written at that moment, the larger object takes about 0.8 ms.
- A value that a saved object holds only for the session, such as an NPC's current target, now moves to the new grid with the object. Before, unloading the old grid could fail with "the Session overlay still shadows row".

## [0.110.4] - 2026-12-28

- A save loads after an object moves to another tile grid, such as a player who walks through a door. If the object's class builds its children by default, the next start failed with "is not reachable through a Class member placement". Everything the object owns now moves to the new grid with it, including children that a constructor, a default field or a script made.
- A save loads after an object that the project places in one grid moves to another, such as an NPC on a schedule. When both grids loaded together, the load failed with "An item with the same key has already been added".
- Saves that already have either problem load as they are, with nothing lost. Rows under the old grid's name get the new one the next time the object changes grids.
- Saving before every grid has loaded keeps the rows of objects in the other grids.

## [0.110.3] - 2026-12-28

- A NeoScript `switch` expression over types allocates about 97% less in the evaluator benchmark, and remembers the answer to each class test as `is` does. An arm that reads its binding no longer builds a scope of its own.
- An `is` binding in a `return`, a lambda or a nested condition is as cheap to store as one in an `if`.

## [0.110.2] - 2026-12-28

- A list keeps an index write when it grows afterward. `list[0] = 9; list.Add(3);` on a local list could put the old entry back.
- A script can change a new list, set or dictionary that a getter returns, as in `bag.Copy.Add(1)`. It failed with "its value ownership could not be resolved". As in C#, the change is lost with the collection.
- Dividing a `Vector2` or `Vector3` by zero in NeoScript gives infinities and NaN, as in C#. It threw a `NeoDivideByZeroError`. Integer vectors still throw.

## [0.110.1] - 2026-12-28

- A save that holds an object placed in a tile grid loads again. In 0.110.0, if the object was created with a constructor, the load failed with "is not reachable through a Class member placement". Saved objects now wait for their grid's content to load.
- A project loads when an object outside every tile grid takes an object inside one as a constructor argument, alone or in a list, such as an NPC route that names a door. In 0.110.0, the load failed with "Constructor argument references missing value". The load now also loads the grid that holds the argument. The same goes for an object whose constructor reads a reference into a grid.
- Reading a reference to an object inside an unloaded grid loads that grid, from C# or NeoScript, for a single reference, a set of them or an object that a script names directly. In 0.110.0 the read failed.
- When a save's value refuses a grid's load, every load that needed that grid is undone too, and can be tried again.

## [0.110.0] - 2026-12-28

- **Breaking.** Each tile grid's content is now its own partition, `world:<grid value id>`, instead of one partition per grid class. Two grids of one class load, preload, observe and unload separately, so a grid no longer needs its own class to load on its own. A grid declared as a member default uses the id of the class that declares the default. Export again with a CLI and Neo Compose version that has this change, after your project is converted. A local save that holds grid content under the old names doesn't load.
- Reading a grid's fields, listing grids or watching one no longer loads its content. The content loads when `Children` is first read, from C# or NeoScript. Until then, a lookup to an object inside an unloaded grid finds nothing.
- `NeoClient.MakeWorldPartitionKey` takes the grid's value id. It took the class id.

## [0.109.0] - 2026-12-27

- Tiles and objects can call `GetLayer<T>()` and `GetLayerLink<T>()` to read their placement layer and owning link, including nested placements. Both return null when detached or when the type does not match. Pull and regenerate Unity bindings to use the new methods.

## [0.108.0] - 2026-12-23

- **Breaking.** A list, dictionary or tuple field that starts as a constructor argument, as in `List<Rank> Men = men;`, is now a list of its own, as in the CLI. Before, the field and the argument were one list, and changing one changed the other. Entries that the project stores keep their ids. The ids of others, such as those a class default builds, change once. A save from 0.107.0 or earlier that changed such a list stored it under the argument's id. That change can be lost, or the save can fail to load. Other saves load as before.
- A save loads after a script removes an entry that the constructor reads, as in `Kept.RemoveAt(0)` with `Copy = ranks[0].Clone()`. The constructor used to receive the changed list and fail, and the whole save with it.
- An unordered list in an object that a script created loads with the entries it was saved with. Each load used to add the entries the constructor builds again. The same goes for an unordered list that a script assigned to a project object.
- After a script removes an entry from an unordered list, later changes in the same script see the entries that are left. `RemoveAt(0)` followed by `Clear()` used to keep them, and a second `RemoveAt(0)` failed.
- `Clone()` called from C# copies the default entries of an unordered list. The clone's list used to be empty.
- A save reloads after a script replaces a field of a nested object that a class default builds from a list, as in `Bag Bag = new Bag([new Rank()])`.
- A field can take an object out of a clone that nothing stores, as in `Rank Deep = box.Clone().Rank`, and a field can keep a tuple argument that holds a list of objects. Such projects used to fail to load.
- Requires `@neocompose/cli` 0.125.0 or later, which exports the same ids for these fields.

## [0.107.0] - 2026-12-23

- Changing languages now refreshes cached getters and collection lookups that depend on localized text. Unrelated cached values stay warm.
- Dialogue lines, choices and member strings can use named variables for plurals, selections and numbers. Export with `@neocompose/cli` 0.124.0 or later to use them. The formatter follows the language of the resolved text, including fallbacks. Explicit C# arguments still take precedence.
- For localized numbers use `{n, number}`. Some languages select different plural forms for fractions in preview and Unity.

## [0.106.0] - 2026-12-23

- **Breaking.** No edit to an authored list moves the saved values of an element that is still in it. 0.103.0 had one exception: the first element to use a nested list, tuple or dictionary from a class default. Every list element and dictionary entry with its own id now names all the defaulted values inside it, and a class default two elements share has no first user. The ids of all defaulted values inside such an entry change once. Saves that changed one of them need their ids remapped, and the SDK doesn't do that. A defaulted value the project already stores as its own row keeps its id. An element with no authored id, such as one a constructor body adds, is still keyed by position.
- The id of a value that a nested object's class fills in no longer depends on which object loads first. It could differ from the id the CLI gives the same value.
- Values saved on a row that `Clone()` copies in a constructor, as in `Kits.Add(Kits[0].Clone())`, or in a class default are kept after the save is loaded again. The clone's fields got new ids on every launch, which lost them.
- A field that keeps or clones a constructor argument, as in `Rank Kept = rank; Rank Copy = rank.Clone();`, is named by its place, as in the CLI. Its id used to come from the argument, so the two fields could swap ids and a write to the argument moved the clone's id. The same goes for an argument inside a list, a tuple or a nested object. The ids of these fields change once. A save from 0.103.0 to 0.105.1 can hold rows for such a field even if the player never changed it, and that save doesn't load until its ids are remapped. When the project passes the constructor a different argument, a save now keeps the value it holds for such a field, as it does for every other field. The value used to go with the old argument.
- Assigning over a field that keeps a constructor argument, as in `squad.Kept = null`, no longer changes the argument itself. It used to reset the fields that clone the argument, and could stop the save from loading.
- A script can change the entries of a list argument that the constructor's body adds an object to, as in `init { Kept.Add(new Rank()); }`. The write used to fail with "not backed by a Neo value row", and a save that replaced the list didn't load.
- A field that a variant overrides keeps the id its class default gives it, as in the CLI. It used to get one of its own.
- Assigning a scalar to a field of a copied object no longer drops the row the field was copied from.
- A project loads when a constructor argument fills an unordered list field, as in `class Squad(List<Rank> men)` with `Men = men`. Loading used to fail with "already belongs to unordered list".
- An unordered list that the project stores with its entries no longer loads each entry twice when a constructor argument fills it.
- A script can pass a list, dictionary or tuple argument on to a second constructor, as in `class Crate(List<Rank> men)` with `Contents = new Drawer(men)`. It used to fail with "already owned by".
- Requires `@neocompose/cli` 0.123.0 or later, which exports listener paths with the same ids.

## [0.105.1] - 2026-12-23

- Fixed dialogue actions that pass the current primary to a lookup group. Single and nested lookups now recognize generated records, including after a deferred action resumes.

## [0.105.0] - 2026-12-23

- Dialogue groups below a lookup now match the exact ordered set of records. Generated methods take one typed argument per lookup. Direct requests use the stored bindings, and queued lines retain the selected records.
- Each inherited condition runs with its own lookup record. Dialogue triggers use the innermost record and keep the dialogue's primary independent.
- Actions can request a dialogue or group using the existing FIFO queue. A synchronous chain can start each dialogue up to 16 times per turn. Further requests for that ID return false and log one warning. Waiting for player input resets the count.

## [0.104.0] - 2026-12-23

- Dialogue groups stop at the first match for `CanTrigger()`. Ranked requests reuse the priority order of unconditional dialogues and still check inherited conditions, visits and recency each time.
- A dialogue resolves linked values when a condition needs its context or when the dialogue starts. For custom resolvers, a failed link during group selection skips that candidate and logs a warning on request. If the failure occurs at startup, the accepted request logs the exception and calls its finish callback without presenting.
- Plain dialogue lines skip Smart Format parsing. Text nodes and options read visit and choice history directly.
- Unlinked dialogue triggers reuse validated scalar comparisons. Numeric references still read live values. Generated dialogues reuse asset views and can share a read-only linked-value map when a node links one asset.
- Generated dialogue groups reuse memory bindings when ranking ties. Custom stores can implement `INeoIndexedDialogueMemoryStore` and advance `DialogueMemoryRevision` when bindings change. Visit counts, timestamps, clock and random draws stay live.
- Playback creates fewer per-option delegates. Generated int and string assignments can update an existing scalar through the leaf writer while preserving row snapshots and change notifications.

## [0.103.0] - 2026-12-22

- **Breaking.** Inserting, removing or reordering authored list elements no longer moves saved values between them. An element's defaulted values used to be keyed by its position. They are now keyed by the element's own id. Saves that changed a defaulted value inside a list element of an authored instance need their ids remapped, and the SDK doesn't do that. An element with no authored id, such as one a constructor body adds, is still keyed by position. Values nested in a list, tuple or dictionary that a class default fills in still move with position for one element: the first element that shares that default. Inserting before it, removing it or moving it changes which element that is.
- Requires `@neocompose/cli` 0.121.0 or later, which exports listener paths with the same ids.
- Generated tile grids have `SaveContent`, the writable save view of a grid's content. It works on a grid reached through an immutable field, as in `farm.SaveContent.Crop.TrySpawn(cell, new Crop())`. Layers that store in Immutable still refuse writes. `Content` on the read-only interface still returns the read-only view. On the concrete class it is `SaveContent`, and no longer throws when the grid is read-only.
- `spriteInfo.File` reads the image a sprite was sliced from, so a script can take another slice with `spriteInfo.File.Slice(n)`.
- A local that holds a field's list, dictionary or set keeps its old contents after the field is assigned another one. It used to follow the field.
- A collection call whose argument assigns another collection to the same field changes the collection the call named. A list entry assigned through an index whose code grows or replaces the list, as in `list[Grow()] = 7`, is written to the list as it is after that code runs. Reading or writing a field of an entry, as in `items[Replace()].Value`, still reaches the list the expression named when that code replaces it. So does a dictionary write whose key code stores the dictionary in a field.
- Assigning a list, set or dictionary to a field of an object that the same script removed from a stored collection is no longer lost.
- A constructor that adds `this` to a list parameter no longer overflows the stack.
- Dialogue conditions, actions and texts reuse pooled script contexts instead of allocating one for each evaluation.
- A list element that a class default supplies keeps its values after a script moves it to another slot and the save is loaded again. A write made to it through a local, after its slot is replaced, is saved too.
- Setting `ScriptDebugSink` also takes effect for functions that already ran.

## [0.102.4] - 2026-12-22

- A boxed list, dictionary, set or tuple stays usable after its slot is removed or replaced. Scripts can write to it, narrow it with `is`, and store it again.
- A list, dictionary or class value that a script takes out of one owner and adds to a Save field moves there instead of being copied. Later writes through the local reach the stored value, and a second Save owner is refused. A Session field given the same value still gets its own copy.
- A dictionary removed from a list and assigned to a field, and a list entry assigned back to its own index, keep the writes made afterwards.
- Replacing a list entry with a literal that holds the entry's own inner list no longer throws a type error.
- A generic class can add tuples that hold collections, and a list inside a generic class value can be written after the value is removed from an object list.
- Writing a tuple to the same `object` list entry twice in one script no longer throws "An item with the same key has already been added".
- A tuple that holds a class value or a list can be replaced by one that holds the same value, as in `Rows = [(item, 2)]`.
- An edit made through a local to a boxed list or tuple is kept when a later write in the same script replaces its entry.
- A boxed list or tuple that a write replaced can be stored again later in the same script, and its locals keep following it. A list assigned to an `object` list entry or dictionary key is stored as that list, not as a copy.
- Adding a list again after one literal stored it twice is refused, as it is in the CLI. Replacing the object that held both copies frees the list.
- An `object` local that holds a list another slot owns can't be stored in an `object` field. Neither can an unstored object whose inner value another slot has taken. Both used to leave two slots sharing one value, and the CLI already refused them.
- A script loop that writes a stored dictionary by a computed key, or edits an entry of a stored list in place, takes linear time. 2,000 writes to `Store.Counts[$"k{i}"]` take 5.5 ms instead of 240 ms.
- A script loop that stores a collection, removes it and stores it elsewhere takes linear time. 2,000 moves take 51 ms instead of 5.4 s.
- Instances that share a templated string's row, such as its member's default, each have their own wrapper. A wrapper C# code holds no longer switches to another instance's text, and its `OnChanged` hears its own instance's changes.

## [0.102.3] - 2026-12-21

- `OnChanged` on a string field with text variables fires when something its variables read changes. So do the owner's listeners for that field, as they do for a getter. Fields without variables, and fields nobody listens to, are unaffected.
- When a text fails while a stored instance replays, the texts that read it no longer run their own variables again. Errors rebuilt from a host error keep it as their inner exception.
- A script local that held a collection keeps its entries after the collection's field, box or tuple is replaced, removed or cleared, and can be stored again. Writes made earlier in the same script are kept too.
- Writing by index or key to a list or dictionary taken out of a Save list no longer throws "not save-owned".
- A local read from a dictionary field follows the local that was stored there once the field is replaced, as a list does.
- `foreach` over a stored dictionary held in a local now includes the entries added earlier in the script.
- Adding a local list that another field already owns to an unordered list now fails, as it does in the CLI, instead of storing the list twice. So does using a released list twice in one literal.
- A closed generic built in one script keeps the entries its fields gained earlier in that script.
- Replaying a stored instance of a generic class resolves its field types from the arguments the instance was created with.

## [0.102.2] - 2026-12-21

- Tile layers with a `TileOffset` no longer lose a strip of tiles at the screen edge when the camera crosses a chunk boundary. Unity's automatic chunk culling ignores the tile anchor, so an offset layer now sets manual culling bounds: the offset, plus any padding its render target provider set in `CreateRenderTarget`, plus the overhang of the sprites it uses. Additional sorting-order maps and perimeter maps share those bounds. Layers without an offset keep automatic culling.

## [0.102.1] - 2026-12-20

- Removing a placed object no longer throws `KeyNotFoundException` when its `OnUnload` hook writes other rows, for example a neighbor's counts. The removal validates again against the rows the hook left and updates the grid index once, so the object stops rendering and its cell is free.

## [0.102.0] - 2026-12-20

- Dialogue text reads its variables from the localized text it fills, in the manifest's `localization.textVariables`, instead of from the dialogue node or option. Localized reads reuse the locale fallback chain, and each text's parse is cached.
- A Localized string field can declare text variables. Reading it fills each `{{neo-var:<id>}}` token with the instance it's read through as `this`. An override adds its variables to its base's.
- A Plain `.RichText` field with text variables fills its tokens on read. A runtime write stores the text as written.
- A text's variables receive their owner the way a getter receives its receiver. Reading a string with variables is faster than a getter that fills a template with `Replace`, and on par with one that concatenates.

## [0.101.2] - 2026-12-19

- Repeated calls to `Pause()`, `Stop()`, `Resume()` and `Flush()` now control the effect on each target instance. Previously, a reused call site could invoke the effect body directly.

## [0.101.1] - 2026-12-19

- Repeated changes to throttled and debounced effects and getters reuse pending deadlines. A throttled effect reuses its subscriptions for the trailing run. Ordinary effects and getters use less memory.

## [0.101.0] - 2026-12-19

- NeoScript effects support throttling and debouncing in seconds, milliseconds or frames. Pause, stop, resume or flush a single instance's effect without delaying other effects.
- `@memo` controls getter caching and notification timing. Reading a stale getter refreshes its value without sending a pending notification early.

## [0.100.2] - 2026-12-19

- Removing the last entry after a dictionary or set reuses a slot no longer hides the next insertion from enumeration.
- Updating a static counter used by a hash function no longer forces a collection-wide rehash. Hash delegates now track ordinary row inputs for scalar keys just as they do for composite keys.
- Cached asset selectors reuse a refreshed record and reject a stale one after a same-ID replacement.
- Stored set membership reuses the primitive index maintained by writes. Tracked reads still observe the entries they depend on.
- Reading one reference on a temporary object resolves the selected ID without building a collection.
- Script field and collection reads reuse the visibility check made when resolving each row. Pending and committed values share dependency tracking.
- Removing, detaching or replacing a placed instance runs `OnUnload` while it can still read its live fields and neighbors. Pending scalar writes join the edit. Incoming assignments win on fields both set, and `OnLoad` sees the final values. A native call may publish intermediate writes. If it replaces the same container, the SDK rejects the stale edit.
- Repeated class and interface tests reuse the result for the current class during tracked reads. Replacing a row at the same ID still changes the answer.
- Repeated collection edits use the field’s storage even when its owner lives in another store. Sparse booleans and copied scalar fields can share a script publication.
- Getter lookups can share a receiver cache even when their hashes collide. Rechecking a getter dependency reuses an idle execution context. Dictionary iteration builds the runtime type of a key-value pair only when requested.
- Replacing a stored number or boolean in a list or dictionary can leave its membership untouched. Nested scalar calls with no temporary roots skip deferred cleanup.
- Effects keep subscriptions to unchanged inputs. Lazy getters skip consecutive duplicate row subscriptions. Completed empty getter scans and scans through list-forwarding enumerators can be reused until their inputs change.
- Looking up a string key in a cached dictionary resolves only the requested entry. Stored dictionaries preserve insertion order without rebuilding the keys on every append. Cloning a class with independent fields copies their current values directly, including empty collections.
- Grid queries leave writes to unrelated grids pending. Scripts can batch edits to collections inherited from constructor defaults.
- Moving an instance validates its placement without revisiting every unchanged default. Scripts can read and override sparse defaults without allocating a second row handle.
- Repeated spawns can reuse variant definitions with private defaults. Grid imports and constructor checks share a class hierarchy index.
- Stored sets reuse their equality index for primitive keys across transactions and skip duplicate additions before staging a write. Editing a virtual field leaves other parents’ field caches intact.
- Synchronous loops reuse their caller’s temporary lifetime. Synchronous setters reuse the caller’s execution context. Nested collection getters share dependencies, and dictionary reads reuse the key index while keeping each result independently editable.

## [0.100.1] - 2026-12-19

- Scripts can read pending scalar edits and stage layer transfers until an observer needs the result. Unrelated grid reads leave the transaction open.
- Completed sequence getters stay reusable across unrelated pending edits. A generator on a local object no longer stores the object just to look for a cache key.
- Fresh script variants install their private defaults without publishing a world change. The first numeric or boolean override on a placed object can share the script’s pending writes.
- Nested getters track their immediate dependencies. Sequences and effects can still recover the exact rows and cells they read.
- Unordered lists apply membership edits to stable snapshots. Placement queries share ownership and layer indexes.
- Local dictionaries and sets enumerate directly from their hash tables while preserving insertion order and mutation checks.

## [0.100.0] - 2026-12-19

- Replace `GetObjectsAtOffsets` on objects and tiles with a `GetObjects` overload accepting `IEnumerable<Vector2Int>`. Rename calls and regenerate bindings. The cell pattern overload is unchanged.

## [0.99.0] - 2026-12-19

- Placed objects and tiles can query objects directly from a sequence of relative cell offsets. Enumeration preserves order and repeated matches, and stops reading offsets when the caller stops.
- Repeated membership checks on larger cell patterns share an index until the offsets change.

## [0.98.6] - 2026-12-19

- Grid updates follow the rows each grid reads. Layers share composition links and track the transforms that affect their own placements. Grid queries can leave unrelated scalar writes in the script transaction.
- Placement queries reuse the indexed owner across loaded grids. Scalar writes no longer search an object's ancestors for a grid.
- Getters share one read buffer until a nested getter needs a separate dependency. Repeated unordered list reads reuse the committed membership while edits preserve active iterators.
- Stored lists can answer direct counts and numeric index reads without allocating a script array. Sampling uses bounded entry caches. Passing a stored collection to a matching typed function or extension no longer validates every entry again.
- Temporary sets and dictionaries defer insertion-order bookkeeping until iteration or slot reuse.

## [0.98.5] - 2026-12-18

- Empty scalar sets and dictionaries on temporary NeoScript objects can stay local until the object needs storage. Aliases follow the same collection when it becomes stored. Lookup caches no longer keep these temporary objects alive.
- Stored sets and dictionaries track the rows their keys and comparers read. Changes to unrelated rows skip parent searches, and removing a key releases its dependencies. Pending collection reads use the field's existing ID.
- Clearing an empty collection already stored in writable data leaves dependent getters cached. A first clear still records an override of an inherited default, and clears respect pending additions.
- Looking for pending collection writes no longer turns unrelated temporary objects into stored rows. A list held in a dictionary follows its original field when that field grows.
- A foreach loop can consume an empty collection from a cached getter without constructing a mutable copy. Other callers still receive independent collections.
- Interleaved spawns can reuse immutable variant construction inputs across transactions. Each client keeps up to eight recipes and checks their source rows before reuse.

## [0.98.4] - 2026-12-18

- A script that keeps an inner list from an unordered list's entry, such as `var v = x[0].D["a"];`, can replace or clear the outer list and still use `v`. Assigning it elsewhere no longer fails with `Cannot set IntMember … from String`.

## [0.98.3] - 2026-12-18

- Read-only NeoScript loops and list materialization can reuse a completed enumerable getter scan while its row and grid dependencies stay current. Partial scans never populate the cache. Filtered iterators that can pause across writes stay live, as do ordinary generator functions. The SDK caches up to 4,096 scalar or stored-row results per scan.
- Script assignments compare stored values before allocating replacements, and mixed-type loops reuse class checks.
- Interleaved spawns in a transaction can reuse construction data from variants whose external inputs are immutable assets. Each instance keeps separate rows and writable fields.
- Immediate calls to parameterless interface methods can use the direct call path after resolving the current class implementation.
- Unrelated reference writes on placed objects can skip grid validation. Variant initialization reuses write plans and replay buffers.

## [0.98.2] - 2026-12-18

- Verified getters rebuild their transitive dependencies only when another reader needs them. Integer comparisons can keep a cached result while the input stays on the same side of each threshold.
- Default sets with stable identity keys can be cached while each caller still receives an independent set.
- Grid writes skip placement validation for unrelated fields. Inserting an object with empty links to existing layers keeps the grid index available for subsequent queries.

## [0.98.1] - 2026-12-18

- Adding or removing a sibling no longer invalidates an object's cached grid cell. Moving or detaching the object still does.
- Getters that build objects or collections can keep their results when their input getters recompute to equal values. Replacing the result still invalidates readers.
- Script execution skips temporary-object searches through stored field IDs. Placing an object with empty attachment links checks its footprint without revalidating unrelated placements.

## [0.98.0] - 2026-12-18

- World objects read a placement’s position and child values without opening the entire object. A child that needs its own row during initialization keeps that identity when its parent opens.
- Placement, removal and replay reuse field indexes and track only the layer inputs that changed. Script functions can reuse selections over immutable asset tables. Changes to the active content invalidate those selections.
- For generated views, `NeoDetachedValue` is now a readonly struct. Regenerate with CLI 0.116.0. Custom vector wrappers still read `memberNode` through the protected property.
- Custom `NSGetterEvaluator.Context` callers that share row caches now pass a `Dictionary<RowKey, RowViews>` for `rowUnwrapCache` and a `RowReferences` for `rowReverseIndex`. Remove `rowCacheKeysByRow` and `RowCacheKey`. The evaluator manages the individual views. Stored collections track enumeration changes on their own row.
- Local saves skip cloud patch tracking. Temporary constructor links, removed grid dependencies and expired list aliases no longer accumulate across repeated placements and variant changes.
- Optional class reads use `NeoMemberClass.HasInstance`. Reading one field leaves other defaults deferred. Regenerate with CLI 0.116.0 to use this in generated properties and collection entries.
- Grid subclasses that call `ReadDirectReference` now pass the object row and one field key. Moving an object with an empty footprint keeps pending ranks and still notifies observers.
- Flat clones defer copying constructor arguments until access. Variant replay reuses temporary indexes, and detached script objects allocate storage only for slots beyond the inline fields.
- Script reads share the stored field map until mutation or enumeration. Removal walks only existing rows. An unload hook can still read deferred defaults without writing them into the save.
- Reuse small synchronous write plans and constructor replay buffers. Store optional row metadata only where needed, and share single enum options across evaluator paths.

## [0.97.0] - 2026-12-18

- Inside a generic class, `new Bag<List<T>>()` and other constructions that wrap the class's own `T` now close it over the instance, in member initializers, methods and delegates. Requires the matching Neo CLI, which stops rejecting these constructions.

## [0.96.1] - 2026-12-18

- Half-offset SmartTiles now cover the original cells at shorelines, sparse edges and holes. Use `TileOffset = new(0.5, 0.5)` and fixed rules whose combined neighbor offsets are exactly right, up and up-right. Other offsets and rule layouts keep their existing behavior.
- Missing samples extend the nearest terrain across the edge, with horizontal neighbors winning ties. Only occupied quarters draw. The renderer uses sparse, collider-free child Tilemaps for corners without an owning cell. Use the layer's primary Tilemap for occupancy and the Unity Grid for cell centers.

## [0.96.0] - 2026-12-18

- Smart tiles select the first matching rule per relative `SortingOrder`. Nonzero orders draw inside the tile layer's sorting group. Order zero keeps the default sprite and owns collisions.
- Grid loading reuses tile buffers and batches SmartTile refresh work. Async loads share the frame budget and the tile write limit across every sorting order.
- Regenerate with the matching CLI. Custom `INeoSmartTileRule` implementations should return zero for ordinary rules.

## [0.95.0] - 2026-12-17

- Nested scripts and `RunTransaction` now reclaim detached Save entries together. Grid membership updates immediately. Saving flushes pending removals, and entries placed again keep their identities.
- With Neo CLI 0.113.0, generated placement results use the NeoScript constructor path. Reading `Ok`, `ErrorCode` or `Message` leaves the result detached. Asking for its row ID still gives it Session storage.
- Regenerate with the new CLI to pick up this optimization.
- Removing a placed Save object now releases its unclaimed Session fields after the object leaves the layer. Fields still reachable through a Session binding survive.
- Repeated NeoScript spawns into unobserved Save layers can reuse a validated object layout. Each placement keeps its own assigned values and clone identities. Reading or saving resolves the remaining defaults.
- Handwritten callers that supply `rowCacheKeysByRow` to `NSGetterEvaluator.Context` now pass `Dictionary<RowKey, RowViews>`. Omit the optional argument to let the context manage it. The JSON member value property is now virtual so object reads can resolve deferred fields.

## [0.94.0] - 2026-12-17

- Set `NeoTileLayer.TileOffset` in cell units to shift tile art while keeping placement, object positions and SmartTile neighbor checks on the original grid. For example, `new(0.5, 0.5)` shifts art half a cell right and up. The offset adds to the Unity Tilemap's existing anchor and defaults to zero.
- Regenerate bindings with Neo CLI 0.112.0 to access the field from C#.

## [0.93.2] - 2026-12-17

- Fix Unity 6 error CS8773 when compiling the SDK's asset clone check. The check now uses C# 9 syntax.

## [0.93.1] - 2026-12-17

- Fix the Unity 6 compile error in the cached object initializer introduced in 0.93.0.
- Keep more NeoScript temporaries local. Eligible new objects and their independent flat asset clones attach together on a successful layer spawn. Reading a clone first still materializes it in Session. Existing objects keep their identity when moving into Save.
- Reuse staging buffers between synchronous world edits and retain unchanged virtual fields and placement links during variant swaps.

## [0.93.0] - 2026-12-17

- Upgrade to CLI 0.111.0 and regenerate together. Generated grid, layer and cell pattern calls now use typed operations in place of the removed `NeoScriptGridQueries.Invoke` method. Immediate generic calls reuse argument buffers for up to four arguments. Handwritten calls to `InvokeGenericStatic` now pass type arguments first.
- Share getter notifications across listeners on the same node, use placement indexes for instance and membership queries, and reduce repeated placement and ownership checks during world edits.
- Keep object layer indexes and unordered list views current across insertion and removal without rebuilding unaffected rows. Read bound layer counts without an instance row. Preserve shared references when scripts keep a removed object and its children.
- Removing a referenced tile or object from a writable layer keeps its identity until the script finishes. This includes tiles displaced by a replacement. The script can place it again using its original read-only reference. The layer writes membership and position. Unplaced objects are reclaimed when the invocation ends.
- Publish independent Session clones directly and stop at shared immutable assets when placing copied values. Reuse ownership checks across grid and layer writes. Moving an unchanged object tree into Save reuses its resolved defaults and the grid’s indexed layer links.
- Reuse resolved generic signatures while continuing to read current receiver bindings and authored implementations. Function bodies remain patchable. Changing a signature, including adding an optional parameter, requires regeneration. The evaluator's generic environment cache now uses a tuple of class ID, ownership and row ID.

## [0.92.0] - 2026-12-16

- Upgrade to CLI 0.110.0 and regenerate once. Changing scripts or initializers can now introduce new combinations of existing generic types without requiring a new Unity build. Generated registrations cover schema declarations. The SDK binds additional class factories, collection views, references and boxed delegates on first use and caches them for subsequent reads.
- A script subclass can use the C# view of its nearest compiled concrete, non-generic parent. The backing row keeps its script identity and overrides.
- Two-parameter class registrations now take separate `key` and `secondKey` arguments in declaration order.
- New combinations in IL2CPP players depend on Unity 6 shared generic code and retained factory methods. We tested the editor path on CoreCLR. IL2CPP player behavior remains unverified.

## [0.91.0] - 2026-12-16

- Upgrade to CLI 0.109.0 and regenerate the Unity project. Generated field tokens now carry typed readers and localization metadata. Their types match the public getters, including read-only collections. Whole-object subscriptions take a shared `NeoFieldSet`.
- Generated wrappers stay cached when unrelated values change. Project clients share a `NeoTypeCatalog` and its reverse indexes. Enum codecs initialize only the requested projection.

## [0.90.0] - 2026-12-16

- Upgrade to CLI 0.108.0 and regenerate the Unity project. Generated projects register once per domain. Single-parameter class factories use their argument directly, and reads reuse the stored type binding.
- Handwritten `RegisterClass<T>` calls now take `key:` in place of `construction:`. Supply the argument itself for one parameter, the full class binding for multiple parameters, or omit it for a wrapper without a stored generic row.
- Boxed enums share a single converter table. Generic enum codecs initialize on first use. Handwritten hosts supply their enum ids through `client.TypeArguments.Register` for nullable and set projections. Use the generated enum option methods directly in place of the removed `NeoEnumOptions<T>.FromOptionId` and `ToOptionId` properties.

## [0.89.0] - 2026-12-16

- Upgrade the Unity SDK and regenerate with Neo CLI 0.107.0 together. The editor and player now require generated project and enum registration. Deferred handles use `NeoDeferredFunction.From` or `NeoDeferredFunction<T>.From`.
- Generic class factories and collection codecs are bound directly. C# hosts that introduce closed types outside the export can register them with `NeoGeneratedTypesSupport.RegisterClass<T>`, `NeoGeneratedTypesSupport.RegisterDelegate<TDelegate, TResult>`, or the matching `NeoGenericBindings.Register…` method. These replace static factory discovery and the unused AOT seed.
- Handwritten wrappers provide names and sprites through `INeoNamedValue` and `INeoTileSpriteSource`. Dictionary inputs must expose a dictionary or typed key/value sequence.
- Centralized CLR type names used by diagnostics.

## [0.88.0] - 2026-12-16

- Load and validate local save files on a worker, reuse the original save envelope, and prepare the committed snapshot off the Unity thread during play.
- Added `NeoSaveOptions.MaxInitializationMillisecondsPerFrame` for replay and `NeoClient.StartProjectAsync` for running initial hooks and effects over multiple frames. Existing generated constructors still start synchronously.
- Set `NeoSaveOptions.PreloadWorldPartitions` to parse world files before binding a save's roots. Partitions still activate on demand.
- Restored doubled braces in argument-free localized text on Unity 7.

## [0.87.0] - 2026-12-16

- Upgrade the SDK first, then regenerate with Neo CLI 0.106.0 for direct project and enum registration, typed name and tile sprite access, and typed deferred functions.
- Removed repeated reflection from NeoScript member resolution, collection and generic conversions, input handling and formatting. The Input System integration compiles only when the package is installed.
- Regenerated classes expose schema-declared names and sprites. For extra properties added in a handwritten partial class, implement `INeoNamedValue` or `INeoTileSpriteSource` explicitly.
- Recompile prebuilt consumers of `NeoEnumOptions<T>` because the conversion delegates are now properties.
- Fixed two Unity 7 editor assembly discovery warnings during synchronization. Sprite import now uses the 2D Sprite package directly.

## [0.86.2] - 2026-12-16

- Reduced allocations during NeoScript evaluation, dialogue selection and constructor replay. Project loading now indexes trigger groups directly and avoids repeated enumeration when normalizing records.
- Fixed Unity 7 compiler warnings in the runtime. Unity 7 uses Smart Strings for localization and still accepts an existing Localization package formatter. Unity 6 continues to use the Localization package.

## [0.86.1] - 2026-12-16

- NeoScript runs at least twice as fast in Unity. Across 89 measured workloads in the Unity 7 editor, every one takes at most half the time it took in 0.86.0, and the typical one takes about a quarter. Calls, loops, branches, strings, vectors, tuples, queries, lists, sets, dictionaries and stored reads and writes are all covered. Some examples, each counted with its loop iteration: a method call on a local object takes 0.28 µs where it took 1.10 µs, constructing an object and reading its fields takes 0.9 µs where it took 99 µs, an interface call takes 0.49 µs where it took 6.0 µs, and a stored field write takes 2.8 µs where it took 9.2 µs. The same workloads allocate 97% less memory, so scripts that run every frame trigger far fewer collections. Results, side effects and errors are unchanged.
- Enum sets no longer scan their selection on every lookup. On a set holding 40 of 48 options, `Contains` on a `NeoEnumSet` takes 23 ns for a hit where it took 74 ns and 19 ns for a miss where it took 154 ns. `Overlaps` and `IsSupersetOf` take about a quarter and 40% of the time they took. In NeoScript, comparing two enum sets (`Overlaps`, `IsSubsetOf`, `IsSupersetOf`) takes about 2% of the time it took, and a stored enum set write takes about 12%. Adding an option a long stored set already holds, or removing one it lacks, looks the option up in an index where it scanned the selection. On a set of 300 options that takes about 4% of the time it took.
- `d.Keys.Contains(.Option)` and the other key lookups on a dictionary keyed by an enum now accept an enum value at every entry point. `Keys.Contains` used to throw `InvalidCastException`.
- A long session no longer grows memory with every interface field read, collection interface call or generic static call from NeoScript. Each such call used to register a temporary object that the client held until the schema changed.
- Disposing a `NeoClient` now lets the garbage collector reclaim it after it ran a NeoScript closure with no receiver. One cache key shared by every client used to hold each such client for the life of the process.
- A `NeoClient` that a callback disposes while its own script is still running is reclaimed too. The rest of that run used to leave the client in caches that outlive it.
- `NeoMemberEnumWritable.Set` copies the option ids it is given. Editing the array after the call no longer changes the stored selection without a write.

## [0.86.0] - 2026-12-16

- Use typed dictionary keys, positional records, read-only collection interfaces, live views and the expanded dictionary and set APIs with the matching Neo Compose CLI. Regenerate the project export and C# together.
- Generated nullable collections now return null for an absent value. Check for null before reading or mutating them. Writable nullable fields support whole-value assignment and clearing.
- Replacing a stored entry releases its old value. Whole assignments can move entries within the same collection. NeoScript enumeration observes dictionary overwrites, skips removed dictionary and set entries and detects additions.
- Generated C# calls retain constructed values returned through out parameters.

## [0.85.42] - 2026-12-16

- The SDK and HelloWorld now compile in Unity 7000.0.0b1. IDE project files live outside the packages so Unity can restore them. Sprite imports use Unity 7’s physics outline setting while Unity 6 keeps its existing physics shape setting.

## [0.85.41] - 2026-12-15

- Constructor replay takes about 27% less time on a project load and 37% less on a later full replay, and a load's replay allocates 38% less memory. On our test export (15,038 stored rows), the replay pass of a load takes 1.17 s in the editor where it took 1.61 s, and a second full replay on the same client takes 0.94 s where it took 1.49 s. That is half the 2.38 s a load's replay took in 0.85.38. Replay installs the same values under the same ids. A root whose rows are all stored now replays once per load where it could replay several times, so the client can hold a few replayed rows in a different internal order.

## [0.85.40] - 2026-12-15

- Closing a save releases the root and arguments cached in shared NeoScript frames. Clearing or destroying a tile renderer also detaches its neighbor matcher so Unity's cached rule tiles can no longer retain the closed world.

## [0.85.39] - 2026-12-15

- Constructor replay takes about 33% less time and allocates 42% less memory. On our test export (15,038 stored rows, 4,082 replayed instances), the replay pass of a project load takes 1.60 s in the editor where it took 2.38 s, and a second full replay on the same client takes 1.51 s where it took 2.23 s. Replayed values, their ids and their order are unchanged.

## [0.85.38] - 2026-12-14

- A tuple literal can no longer store a collection that a placed slot already owns, as in `neo test` (ryanbliss/neo-compose#3257). After `Store.NL = [l]`, each of `Store.Pair = (l, 2)`, `Store.Pairs.Add((l, 2))` (ordered or unordered), `Store.Pairs[0] = (l, 2)` and `Store.ByKey["a"] = (l, 2)` now throws "already owned" where it used to store a copy. So does `B.Pair = (A.Pair.Item1, 2)`, and a Dictionary or Set element too. Write `(l.ToList(), 2)` to store a separate copy. A tuple read whole from a slot is still copied (`B.Pair = A.Pair`, `B.Pairs.Add(A.Pairs[0])`), and a tuple an unplaced holder stores still refers to the list.
- A whole assignment of tuples keeps the lists it takes from the List it replaces, as in `neo test`. `A.Pairs = [(A.Pairs[0].Item1, 5)]` moves the list where it used to throw "already owned". A whole List or Dictionary of tuples read from another slot, as in `B.Pairs = A.Pairs` or `A.Pairs = A.Pairs.Where(...).ToList()`, is copied where it used to throw.
- A local list or dictionary stays shared with an unstored holder in more cases, as in `neo test` (ryanbliss/neo-compose#3244). After `b.U2.Add(l)` on an unordered list, `l.Add(2)` changes the entry. A local list of dictionaries assigned to a field stays that field's list, so `o.Add({})` after `h.LD = o` changes `h.LD` too. Replacing a dictionary field (`h.Dict = {...}`) lets the local dictionary keep its inner lists, which other variables still share.
- Adding an entry back to an unordered list after `Clear()` or `Remove()` keeps it the same list, as in `neo test` (#677). After `Nested.Clear(); Nested.Add(e);`, `e[0].Add(4)` changes the entry. It used to throw `List constructor field 'Item' requires a collection value`.
- Adding the same local list to a second unordered entry in an unstored holder now copies the list. Each unordered entry has its own identity. Subsequent edits to the local affect the first entry.

## [0.85.37] - 2026-12-13

- NeoScript can build a `Color` from computed components with `new Color(r, g, b)` or `new Color(r, g, b, a)` (ryanbliss/neo-compose#2414). Alpha is 1 when left out. A channel outside 0 to 1, or one that is not a finite number, throws, as a stored Color write already does. A project that computes a `new Color(...)` needs this version; earlier versions throw `Unsupported vector constructor 'Color'`.

## [0.85.36] - 2026-12-13

- A local list of lists assigned to a field stays that field's list, as in the TypeScript runtime (#374, ryanbliss/neo-compose#3237). After `h.Val = o`, `o.Add([9])` changes `h.Val` too, where it used to change a separate copy. Replacing the field (`h.Val = [[9]]`) lets `o` keep its entries, including the inner lists other variables hold.
- Adding a literal to an unordered list of collections stores the local collections it holds as the entry's own, as an ordered list does. After `b.Nested.Add([l])`, `l.Add(2)` changes the entry, and storing `l` in another stored slot is refused as already owned; call `ToList()` to store a copy. A stored list inside the literal is shared when the destination is not stored yet and refused as already owned when it is, where it used to throw `Cannot set IntMember … from String`. Adding a stored collection directly (`b.Nested.Add(other.Lists[0])`) is unchanged.

## [0.85.35] - 2026-12-13

- A write to an unstored result that a memoized getter returned now belongs to the caller who wrote it, as in `neo test` (#616). After `NeedsResult n = P.Needs; n.Total = 99;`, `P.Needs.Total` gives the getter's answer again, and enclosing getters that read `P.Needs` keep their answers. This also covers adding to a list the result holds, writing one of its entries, and passing it to a function that writes it. The caller keeps the object it wrote, and the next read evaluates the getter again. Reads that don't write still share one memoized result, and memo hits cost nothing extra. Each evaluation of a getter that returns an object, list or other collection now also listens to its result: one entry for each unstored object it returns, directly or in a collection, or one per row for a row-backed result. A getter that returns another getter's row-backed result also walks that result's rows on every evaluation, which costs time in proportion to its row count. Two callers that read the same result before either writes still share that one object, and a list held in a memoized tuple is still shared. Call `Clone()` before writing to get a separate copy.

## [0.85.34] - 2026-12-13

- A List or Dictionary literal stored in an instance field outside a constructor, or in a static field, now holds the caller's collection itself, as the TypeScript runtime and C# do (ryanbliss/neo-compose#2624). After `h.Val = [l]` or `Store.Vals = [l]`, `l.Add(2)` and `h.Val[0].Add(3)` change one list, where they used to change separate copies. Assigning the same literal again (`h.Val = [l]` twice) keeps that list. A literal that holds one local collection twice (`[l, l]`) still copies it into each entry. Because `l` is now the stored entry, putting it in a second stored slot afterwards is refused as already owned, as `Add` already refuses. Call `Clone()` to store a separate copy. Storing a constructor's collection argument as a literal entry (`Val = [v]`) is unchanged.

## [0.85.33] - 2026-12-13

- Count, Any and Contains skip unnecessary ordering through Reverse and Concat. Ordered windows and custom comparers retain their evaluation rules.

## [0.85.32] - 2026-12-13

- Newly compiled List and IEnumerable queries stream results, support ElementAt, and avoid full sorting for ordered endpoints and ranges. Repeated traversal runs callbacks again. Use ToList() to take a snapshot before indexing or reuse. Previously compiled queries keep their eager behavior.

## [0.85.31] - 2026-12-13

- Cloning values with collection constructor inputs skips redundant member lookups for shared assets. This speeds up the first read of getters that clone many values.

## [0.85.30] - 2026-12-13

- Removed `NeoGeneratedClassValue.ThrowReadOnlyMembership`. Generated classes stopped calling it in neo-compose #2800; re-export generated classes with a current CLI before updating.

## [0.85.29] - 2026-12-12

- SDK schema tests reuse abstract member lookups when validating read-only overrides in deep inheritance chains.

## [0.85.28] - 2026-12-12

- Newly compiled NeoScript dictionary loops that deconstruct keys and values skip redundant comparer calls. Explicit dictionary lookups still use the comparer.

## [0.85.27] - 2026-12-12

- Replacing an object in a field, static, list or dictionary can keep a child from the previous object. Storing the replacement in a second slot still requires a copy.

## [0.85.26] - 2026-12-12

- Generic class methods now use the receiver's type arguments for interface parameters and return values. Passing a list to `IEnumerable<T>` no longer fails when the caller has no binding for `T`.

## [0.85.25] - 2026-12-12

- A script can move a boxed list or dictionary to another slot after replacing its owner. The original alias still sees the same collection, and a second owner is refused.

## [0.85.24] - 2026-12-11

- When a value already has an owner, Unity names the conflicting fields, collection entries or comparer when it can resolve them.
- A script can store a boxed list or dictionary again after removing its entry. The collection keeps its values and still rejects a second owner.
- Moving a list of objects to a new dictionary key keeps the objects available.

## [0.85.23] - 2026-12-11

- Creating a subclass without a constructor now runs its base constructor, including across intermediate classes. Optional arguments use the base constructor's defaults.

## [0.85.22] - 2026-12-11

- Reading a cached class property after an inventory transfer no longer turns the item into a dictionary and breaks the generated C# getter.
- NeoScript can add and remove enum options and dialogue references in a set inside a list.
- Adding an item to a local dictionary's list now survives a write to a stored dictionary in the same script.
- A constructor helper, callback or setter that stores a local list keeps the same list as its caller.

## [0.85.21] - 2026-12-11

- A script can read a spawned object's new position through a local variable it kept across the spawn, even if the evaluation context changed.
- Variant initialization sees earlier writes from the same script. A Base variant now reuses its first construction when the object moves into the save or changes variant.

## [0.85.20] - 2026-12-11

- A sprite held across a variant swap now reads the incoming variant's field when the swap clears a previous write. The live sprite and the saved object agree without a reload.
- NeoScript functions can return a filtered list of owned class instances. Calling another function with the result keeps the matching objects available.
- A dictionary extension can read a set of references to saved objects from a Session dictionary. The runtime now checks each selected object in its own store.

## [0.85.19] - 2026-12-10

- A getter watch no longer goes silent when several watched getters read the same memoized getter. Before, if checking one of them started another notification pass, some of the others could be left waiting to be checked with nothing scheduled to check them. Their C# `OnChanged` watchers and NeoScript subscriptions then stayed quiet until something read the getter. Now every watched getter is checked or recomputed before its watchers are notified.

## [0.85.18] - 2026-12-10

- `Variants.X.Initialize()` runs the class constructor once, and a nested child's constructor once. Spawning the object, or its first `ToVariant`, reuses that construction instead of running the constructors again. The new object equals the same save loaded cold: a spawned object's save stores only what differs from its construction, as a loaded one's does.
- A lookup variant built from C# with `Initialize(row)` records its row, so a saved instance loads.

## [0.85.17] - 2026-12-10

- A `Reference<T>` to a null-checked `readonly T?` member runs. The runtime accepts it when the row's member is readonly, including virtual and override readonly members. Before, it failed with "… is a SpriteInfo?, but the reference declares SpriteInfo." A mutable `T?` row still refuses a `Reference<T>`.
- A `Reference<T?>` to a `T` member loads and runs. Writing null through it fails with "… is an int, which can't hold null." instead of storing null in the non-null row.

## [0.85.16] - 2026-12-09

- A same-class `ToVariant` swaps the variant on the placed object. The object's GameObject, its child renderers and their C# wrappers survive, and the new variant's root and child overrides show. Before, the first swap after `Initialize()` could destroy and rebuild the GameObject, and swapping back and forth could leave a child override's old sprite on screen.
- A variant swap runs no constructor, for the root or any nested child, once the object has expanded: after it is spawned or loaded, or after its first swap following `Initialize()`. Each child reuses what its parent's construction already built, or its own construction from an earlier expansion. A swapped object equals the same save loaded cold.

## [0.85.15] - 2026-12-09

- A getter that read another memoized getter recomputes only when that getter's value changed, not whenever something it read changed. An effect whose getter inputs all re-read equal does not run. This applies to getters returning a number, string, bool, enum option or class row.
- A getter change that re-reads to an equal value calls no handler. This covers NeoScript getter subscriptions and C# field watchers that re-read the getter. A getter returning a stored list still calls its handlers when the list's entries change.

## [0.85.14] - 2026-12-09

- A NeoScript member write or collection change through a local list, a nested list or an `is` binding lands on the Save row the local holds. `lying.Data.Days -= 1` inside `foreach (PlacedItem placed in cells[i])` no longer fails with "Member 'Days' is not Session-owned". A write that reaches an Asset row this way is still refused.

## [0.85.13] - 2026-12-08

- Removing an object keeps a value that a stored constructor call still names, even when nothing in the save reaches that call. Such a save loads again instead of failing on a missing constructor argument.

## [0.85.12] - 2026-12-08

- Creating a reward that references an already placed skill stops searching after the first field or entry holding that skill.
- Object fields and list entries can hold a class instance by reference. A member write through an object-to-class cast uses the held instance's storage.
- Boxed dictionaries and tuples keep ownership of their nested class values. Assigning the same class twice through a nested list is refused.
- A boxed collection can store repeated local lists of scalar values.
- A nullable dictionary initialized to null stays null on new instances.
- NeoScript functions can take and return sets of dialogue IDs through concrete and interface calls.

## [0.85.11] - 2026-12-08

- A list selected by a constructor-assigned reference can be updated without storing the object that holds the reference.
- Removing a tuple from a list or set frees its class value for reuse.
- A new instance can store a boxed tuple, list or dictionary. Changes made through the original list remain visible through the box.
- Clearing or replacing a stored collection of boxed class tuples releases the items for reuse.
- Generic method overrides inherit omitted type parameters from their base method.

## [0.85.10] - 2026-12-08

- Unordered list initializers replace their declared defaults. A removed constructor entry retains its identity when a save reloads.
- A dictionary assigned inside a generic tuple keeps the element types needed for reads and reloads.
- A generator can read a captured object after a temporary object adopts it.
- Sparse delegate and action overrides inherit their positional signatures. Missing class fields report an object access error.

## [0.85.9] - 2026-12-07

- Constructing an object that borrows an authored immutable class instance skips placement of that instance, so other objects holding it add no work to argument placement.
- Variant interface dispatch reuses the inheritance relationship found during candidate lookup for non-generic class and interface arguments.
- A dictionary query still reads a key removed and re-added with the same text, even with a non-reflexive comparer. Reading the entry makes no calls to the authored comparer.
- An enumerator returned from a generic NeoScript class or method keeps its element type when consumed from C#. Base-typed reads of generic subclasses support generated collection and vector arguments.
- HelloWorld includes the Neo sources for the classes, interfaces, and enums in its stored project.

## [0.85.8] - 2026-12-07

- Concatenating null string operands yields an empty string. Updating an instance field that shares a default row preserves the original default.
- SpriteInfo `==`, `!=`, and collection membership compare file and slice values across literals, fields and image slices (#559).
- Generic interpolation and debug logging retain declared sequence element types without advancing the sequence (#408).
- The editor recognizes a local export when deeply nested content precedes its metadata (#575).

## [0.85.7] - 2026-12-07

- Unity preserves closed generic types for indexed lists, static calls on classes constructed over a Set, and reflected references. Nullable stored collections and enum Sets now load and evaluate correctly.
- Float arithmetic rounds operands consistently with NeoScript. Empty sprite frames stay empty, and required class-result errors identify whether a function or a property produced the value.
- Generated C# can pass an optional source label to the class reader. Existing generated callers keep the property getter default.

## [0.85.6] - 2026-12-07

- Fixed: a generator keeps an in-memory argument or receiver that becomes rows before the host first steps it. A function that created a generator over a new object, wrote a field that turned the object into rows, and returned the generator failed on the host's first `MoveNext` with "Class value '…' is no longer stored". With no temporary rows in the execution yet, the generator's captured values were never marked as escaped. The rows they later became counted as the execution's temporaries and were reclaimed when it ended. Creating a generator now always marks its captured in-memory objects as escaped. That covers an argument, an entry of a list argument, and the receiver. A vector or color taken from an in-memory object's field, whether captured or yielded, no longer turns its owner into rows when it escapes (#620). No API changes.

## [0.85.5] - 2026-12-07

- Performance: a getter that stores another getter's result in its own, as in `result.Needs = this.NeedsEvaluation;`, keeps both results in memory. Reading a shared result's fields used to turn it into rows so the reader could hear later writes, and storing it copied those rows. Every later write to the outer result then went through rows and a commit. A reader now notes the shared result itself, a write to it tells that reader, and the stored member is an in-memory copy. In Neowyn, scoring plant needs once and storing the result was 3–4× slower than scoring them twice. Against scoring twice on this release, a steady night's median is 192 ms against 200 ms (716 ms before), placing a seed 29 ms against 32 ms (118 ms before), and placing an apiary 58 ms against 59 ms (277 ms before). Single nights in both range from about 115 to 290 ms (#618). No API changes.
- Performance: an object a generator yields stays in memory. Each `yield return` marked the generator's new values as escaped, and that check turned an in-memory object into rows. Adding the yielded value to a result's list then turned the result into rows too. A getter that builds its lines with a `yield` helper now runs about as fast as one that adds them to a `List`: 0.06 ms instead of 0.52 ms against 0.04 ms in a small benchmark (#618). No API changes.

## [0.85.4] - 2026-12-06

- Fixed: a watched getter that builds temporary rows no longer re-evaluates forever while any class implements `OnUnload`, `OnDisable` or `OnDestroy`. In Neowyn, a getter that stored another getter's result in its own unstored result (`result.Needs = this.NeedsEvaluation;`) and then built a `NeoCellPattern` overflowed the native stack. The getter's evaluation reclaimed the temporary rows it built, and those counted as departed rows it had read. So when the drain ended it forgot its answer and told its watchers, and their reread built the temporaries again. An answer read outside lifecycle hooks never reads a kept departed row, so it now stays in the memo when the drain ends. An answer read inside a hook is still forgotten (#614). No API changes.
- Fixed: passing an unstored result's `List` to a function that adds to it, as in `this.Score(r.Scores, 1)` where `Score` calls `lines.Add(...)`, keeps the writes. Unity copied the list into a new array at the call, so the function's `Add` went to the copy. It now passes the result's own list, as `neo test` does (#615). No API changes.

## [0.85.3] - 2026-12-06

- Performance: while no stored equality index can be staled from below its entries, a committed write checks only its own row and its parent for indexes to drop instead of walking to the root. Without an authored comparer row, a dictionary's index depends only on its own row, and a set of strings, numbers, bools, enums, vectors or colors only on its row and its entries. In Neowyn, a night that grows the garden takes 24% less time and a `ToVariant` swap 20% less (#612). No API or behavior changes.

## [0.85.2] - 2026-12-06

- Performance: spawning a NeoObject places its type sources with less work. A member's declared type is computed once per schema resolution instead of on every visit, a declared type that names no param no longer reads the slot's env, and a source path of plain keys is written and read without the JSON serializer. In Neowyn, an XP drop allocates 54% less and takes 22% less time, and a night that grows the garden allocates 32% less (#611). No API changes, and placement results are unchanged.

## [0.85.1] - 2026-12-06

- Fixed: a script that spawns a record and then reads one of its structured fields, as in `TrySpawn(cell, drop); drop.Position = new(drop.Position.x + 0.5, …)`, no longer fails now and then with "Cannot index into string with key 'x'". When the shared row cache passed its bound mid-script, the running script was left on a retired evaluation graph that later commits no longer refreshed. The cache is now bounded in place, so a running script stays on the live graph (#606). No API changes.
- Performance: a NeoScript write to one field of a structured leaf, such as `Progress.x++` or `Tint.a = 0.5`, stores the row through the leaf write path instead of preparing and committing a full write plan, as a whole assignment already did. A row that placement validation can read still goes through the plan: a `Position` or `Cell`, a row under a tile or grid, a collection entry or unnamed row, and a row a built grid index depends on. In the new `VariantSpawnPerformanceTests`, 980 field writes (ten ticks of 98) take 3.7 ms instead of 10.6 ms and allocate 0.5 MB instead of 2.2 MB (#607). No API changes.
- Performance: a departure hook (`OnUnload`, `OnDisable` or `OnDestroy` on a receiver that left the data) no longer turns the getter memo off for every getter. A getter that read a departed row is memoized with the departed view it read under, serves only readers in that view, and is forgotten when the drain releases the departed rows. A getter that read no departed row keeps answering from the shared memo (#604). No API changes.

## [0.85.0] - 2026-12-05

- Tests: the vendored registry and globalization parity fixtures carry Compose's new wording for a value that does not convert implicitly, such as "Type 'string' does not convert implicitly to 'ImageRef'.", under the `no-implicit-conversion` rule (ryanbliss/neo-compose#2385). No runtime or API changes.
- Removed: the evaluator no longer reads the legacy `textOp` `format` IR, and `TextOpKind.Format` is gone. Compiler revision 20 lowers `ToString(format)` through the primitive member, and only a revision 19 or earlier body carries the old form. Loading such an export still works. Running one of its bodies fails the existing revision check first, which says to run `neo pull` and `neo export`. "Unknown numeric text operation 'format'." appears only for a stale op inside a body stamped revision 20. `int.Parse(s)` and `int.TryParse(s)` keep their `textOp` form (ryanbliss/neo-compose#2464).
- Fixed: a value positioned under a binding view, such as an entry of the `List<int>` in `new Box<List<int>>([1, 2])` or a collection boxed in `object`, derives the same virtual id in Unity as in Compose. Unity hashed the view as an inline member, and Compose hashed it as the type it stands for, so a Compose-derived id at that position never matched Unity's. Unity now spells the view as its type, byte-identical to Compose's `typeBindingKey` (ryanbliss/neo-compose#2540). A value a save from an earlier release wrote at such a position sits under the old id, so it loads as its constructed value instead. The old row stays in the save as an orphan that nothing reads. No API changes.
- Fixed: a virtual id over text quotes that text exactly as Compose's `JSON.stringify` does. A dictionary key or class id holding U+0085, U+2028 or U+2029 derived a different id in Unity, which escaped those characters, and a host that set Newtonsoft's `EscapeNonAscii` as its default changed every binding view id over non-ASCII text, such as a class id `boîte` (ryanbliss/neo-compose#2540). As above, a value an earlier save wrote under such text loads as its constructed value. No API changes.
- Changed: `INeoSpriteObjectValue.Sprite` is `Sprite?`. A required sprite member can hold the Empty sprite, which resolves to no Unity sprite, so the contract returned null under a non-null type. Generated C# types every sprite read `Sprite?` too, including type arguments, so the sprite animation classes are `NeoSpriteAnimationSegment : NeoAnimationSegment<Sprite?>` and `NeoSpriteAnimationSegmentTrack<TChild> : NeoAnimationSegmentTrack<TChild, Sprite?>`, and the exported C# no longer warns on them (ryanbliss/neo-compose#2462). Stored sprite lists stay `NeoList<Sprite>`, and a constructor input that is directly a required sprite stays `Sprite`. The renderer already treated a null sprite as no art, so behavior is unchanged. Code with nullable annotations on can see new warnings in two places. Dereferencing `obj.Sprite` or a generated sprite getter without a null check, as in `obj.Sprite.bounds`, warns that the value may be null. Assigning a `NeoSpriteAnimationSegment`, which is a `NeoAnimationSegment<Sprite?>`, to a `NeoAnimationSegment<Sprite>` variable warns that the type arguments' nullability differs. Check for null first, or declare the variable with `Sprite?`.
- HelloWorld sample: regenerated its C# from Neo Compose. System classes list their members in the sorted order the server stores, so world-class constructors take `Collider, Enabled, Name, Position, Size` and the error classes list `InnerError` before `Message`. `NeoObject`, `NeoSpriteObject`, `NeoSpriteObjectBase` and `NeoTile` also pick up current system doc comments. The checked-in files were older than the sample's stored project. New projects now store system classes in this order too (ryanbliss/neo-compose#2509, ryanbliss/neo-compose#2901). No package API changes.
- Tests: the P127 types parity fixture pins declaration patterns (`x is List<CastCat> c`) on collections that cross a generic `T` through a delegate, a `List` entry, a tuple element and interface or delegate variance (ryanbliss/neo-compose#2595). Its export is regenerated with deterministic ids, so every generated id in `P127TypesParity` changes once. No API changes.
- Tests: the variant selector and variant constructor argument parity fixtures are byte copies of their compose sources again, and their exports are regenerated from them. An unused second copy of the globalization parity fixture under `Tests/P127GlobalizationParity/` is removed. The P127 types and equality parity fixtures take compose's shorter ownership refusal expectation, `is already owned by` (ryanbliss/neo-compose#2939). Neo Compose CI now fails when an SDK fixture copy differs from its source (ryanbliss/neo-compose#2518). No API changes.

## [0.84.1] - 2026-12-03

- Fixed: a NeoScript `Dictionary<string, V>` enumerates in insertion order for every key, as a .NET `Dictionary` does. Keys such as `"1"` and `"2"` were listed first, in numeric order, to copy JavaScript's object order, so `d["b"] = 0; d["2"] = 0;` enumerated `2, b`. It now enumerates `b, 2` (ryanbliss/neo-compose#2451). A callback operator such as `Select` reads each dictionary value when its entry comes up, as .NET does, so a callback that overwrites a later entry sees the new value and one that removes a later entry skips it. Both used to see the entries as they were before the first callback. No API changes.
- Fixed: NeoScript collection and string failures throw .NET's error classes and messages. A List index outside the list, in a read, a write or `RemoveAt`, throws `NeoArgumentOutOfRangeError` with "Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'index')", and `Insert` throws it with "Index must be within the bounds of the List. (Parameter 'index')". They threw `NeoIndexOutOfRangeError` with "List index out of bounds". A missing Dictionary key throws "The given key 'k' was not present in the dictionary.", naming an enum key by its option (ryanbliss/neo-compose#2412). `Substring`, `PadLeft` and `PadRight` throw `NeoArgumentOutOfRangeError` with .NET's messages, such as "startIndex cannot be larger than length of string. (Parameter 'startIndex')" (ryanbliss/neo-compose#2413). A `ToDictionary` duplicate key throws .NET's "An item with the same key has already been added. Key: a" instead of "ToDictionary() found duplicate key 'a'." (ryanbliss/neo-compose#2441). `catch (NeoArgumentError)` still catches the out-of-range failures. No API changes.
- Fixed: a readonly static collection takes `Add`, `Clear` and indexer writes, as in C#, where readonly guards only the slot. `RoStore.Shared.Add(9)` on a `static readonly List<int> Shared = []` threw "Static member 'Shared' is read-only and is set only in its initializer." A readonly List, Set or Dictionary static now takes entry writes, as a readonly class static takes field writes. Assigning any readonly static, and every write to a readonly scalar, tuple or vector static, is still refused (ryanbliss/neo-compose#2387). No API changes.
- Fixed: a readonly collection nested in another readonly member, as in `class P { public readonly Q Inner = new(); }` over `class Q { public readonly List<int> Xs = []; }`, is no longer a constant every instance shares. Adding to one `P`'s `Inner.Xs` changed every `P`'s, and a static's write read back empty after a reload (ryanbliss/neo-compose#2387). No API changes.

## [0.84.0] - 2026-12-02

- An override that renames its parameters, as in `public override bool Equals(object? other)`, reports its own names. A null passed to `S(string t)` overriding `S(string s)` fails with "Function 'S' was passed null for non-nullable parameter 't'." instead of naming `s`. Function rows read the new optional `argumentNames` field (`FunctionMember.argumentNames` and `NSFunctionMember.argumentNames`), aligned with the declaration's parameters; a row without it inherits the nearest declared names, so existing exports load unchanged (ryanbliss/neo-compose#2410).
- An override chain may be any depth, as in C#. Past 16 overrides, a property override lost its inherited getter and return type, and past 32, calls failed to resolve a function override's signature. Using a member on a cyclic chain throws an error naming a member on the cycle, as in "Circular override chain detected at 'fn-a' while resolving 'fn-a'." `NeoSchemaClassInheritance.WalkExtendsMemberChain` drops its `maxHops` parameter (ryanbliss/neo-compose#2487).

## [0.83.2] - 2026-12-02

- Fixed: a NeoScript `float` divided by zero gives an infinity or NaN, as in .NET and the TypeScript runtime: `1f / 0f` is positive infinity, `-1f / 0f` and `1f / -0f` are negative infinity, and `0f / 0f` and `x % 0f` are NaN. It threw `NeoDivideByZeroError` instead (ryanbliss/neo-compose#2377). `int` and `decimal` division by zero still throw, and so does float vector division (ryanbliss/neo-compose#2728). No API changes.
- Fixed: a sum of negative zeros stays negative zero, as in .NET. With `z = -0f`, `z + z` came out as positive zero, so `1f / (z + z)` was positive infinity (ryanbliss/neo-compose#2377). No API changes.

## [0.83.1] - 2026-12-01

- Fixed: a save, including a save record's `dataJson`, loads when it nests up to 256 JSON levels deep, the limit `project.json` already had. Saves stopped at Json.NET's default of 64, and a stored closure carries its compiled body, so a saved lambda with a long expression could fail to load with "The reader's MaxDepth of 64 has been exceeded". Compose now exports a chain of one operator as a single node and refuses a statement nested past 192 levels, so any body it compiles fits with 64 levels to spare (#472). No API changes.
- Fixed: a value partition and a save's value rows convert to typed values at the same 256 levels. They converted at Json.NET's default of 64, so a partition holding a closure with a deep body threw "The reader's MaxDepth of 64 has been exceeded", and a save holding one was reported as unreadable (#472). No API changes.
- Fixed: a save record's `dataJson` keeps a date-looking string as a string, as the rest of a save does. It was read as a date and could be reformatted on the next save. No API changes.

## [0.83.0] - 2026-12-01

- An unbound Lookup judges a generic class row by its stored `genericBindings` before its slot, as the server does. A row stamped `DerivedPair<Seed, Tool>` that no member places is refused as a `DerivedPair<Seed, Seed>`. It used to be accepted. An interface slot that loses an argument to an owner's param nothing closes, such as `IHolds<T>` read without its owner's `T`, now leaves the row open, as the matching `Box<T>` class slot does. Before, the row was refused.
- A NeoScript read of a member a class declares or inherits named `Id` returns that member, as the generated C# property does. `class Tagged { public int Id = 0; }` stored in a static read the row's string id instead, so `TaggedStored.Id * 10` failed with "Arithmetic operand is not numeric: string". Classes without an `Id` member still read their row id.
- The evaluator runs a list `Reverse` mutation, which Compose now compiles for a `list.Reverse()` or `list.Reverse(index, count)` statement on a `List<T>`. It reverses the list in place, as C#'s `List<T>.Reverse` does, for locals, aliases, statics, fields and stored lists, and throws `NeoArgumentOutOfRangeError` or `NeoArgumentError` for a bad range. Reverse on an `IEnumerable<T>`, a query result or a set stays LINQ's. No API changes.
- A default value moved out of its field by a script, as in `var c = p.Pet; p.Pet = new Cat(); p.Other = c;`, can be stored in another field. When `p` was stored, the write failed with "Class value '…' is already owned by parent value '…'", because the SDK still counted the value's old field as its owner. No API changes.
- Fixed: a nullable `List` or `Set` field whose default is null, as in `List<Cat>? L = null`, reads null in NeoScript until a script assigns it, as on the server. It read as an empty list. The same holds for a generic field, a static, and a class default that sets the field to null. The generated C# property is still a non-null `NeoList`/`NeoSet` that reads the null list as empty and binds a list on its first write (#530). No API changes.
- A field that stores a NeoScript constructor's `List`, `Set` or `Dictionary` parameter gets its own copy of the argument, as a generated C# constructor rematerializes an `IEnumerable` (writable-context spec §7). A body store such as `Val = v` keeps the field and the caller's collection apart, for a `Set` or `Dictionary` and a `List<T>` parameter as already for a local `List`, and so does a store into another object's field (`s.Val = v`). Only an assignment in the constructor body's own statements copies. A function or callback the body runs stores a `Set` or `Dictionary` as it is given. Any local `List` stored into a `List` field of the object being constructed is still copied, as on 0.82.0, whether a helper, a callback or the body itself stores it, so a body-local list stored and then changed (`v = [5, 6]; Val = v; v.Add(7);`) keeps 2 entries here and 3 in the TypeScript runtime and C# (ryanbliss/neo-compose#2631). A stored collection argument no longer fails with "already owned". Nested collections are copied too, including a `Dictionary<string, List<int>>`'s lists. Class entries keep their identity, so storing an owned collection's Class entries again is still refused, including through a list literal argument (`new S([h.Cats[0]])`). Assigning a `List`, `Set` or `Dictionary` field a collection that holds the field's own Class entries now keeps them instead of refusing them as already owned, so a constructor that stores the same Class-entry argument twice, or `h.Cats = h.Cats.ToList()`, works. The parameter itself is still the caller's collection, a `Reference<…>` field still references it, and a `T` parameter still aliases. Replaying a stored static whose constructor copies a Class-entry argument keeps the entries the stored row's fields own, in each store, instead of refusing them as already owned. That covers a `List`, a `Dictionary`, a nested `List` and `Save` storage. This replaces 0.82.0's "the caller's list and the field stay one list". Storing the argument as a list literal entry (`Val = [v]`) still differs from the TypeScript runtime; see ryanbliss/neo-compose#2624.
- An override keeps its own parameter defaults, and a call fills omitted arguments from the declaration it binds to statically, as C# does. With `B.F(int x = 1)` overridden by `D.F(int x = 2)`, `new D().F()` passes 2 and `B b = new D(); b.F()` passes 1. A `base.F()` call uses the base's default, and a call through an interface uses the interface member's. Before, every call used the root declaration's defaults. Function rows read the new optional `argumentDefaults` field (`FunctionMember.argumentDefaults` and `NSFunctionMember.argumentDefaults`); a row without it inherits, so existing exports load unchanged.
- NeoScript shares values the way C# references do while no stored root holds them (writable-context spec §8.1). A row is placed when its owner chain reaches a stored root: a static, a member's value, a stored row, or a Session value the host supplied, such as `this`. An object a script built with `new` and hasn't stored yet, or one a write let go (`w.One = null`), refers to its entries and collections without owning them, as a local does. This matches the TypeScript runtime.
  - `var f = new Farm(); h.Cats.Add(f.Cats[0]);` puts the one cat in both lists. It was refused with "already owned". A later `f.Cats[0].Lives = 3` shows through `h.Cats`.
  - Storing a let-go object's entry or collection stores that same value. After `var f = w.One!; w.One = null; Store.Cats = f.Cats; f.Cats.Add(new Cat());`, `Store.Cats` sees the `Add`. This replaces 0.82.0's copy into the new owner, including for the object's own fields (`h.Pet = p`).
  - A value a placed slot owns is still refused anywhere else ("already owned … Call Clone()"). Storing an unplaced object is refused when it holds one value in two slots, or holds a value another placed slot owns, so `Store.Farms.Add(f); Store.A = f;` fails. The local version, `w.Farms.Add(f); w.Two = f;`, returns C#'s result.
  - A collection slot takes an unplaced object's collection itself: after `p.Items = [1]; g.Items = p.Items; p.Items.Add(2);` both read two entries. So does a list or dictionary entry: `h.Lists[0] = other.Lists[0]`, `h.Map["k"] = other.Map["k"]` and `h.Map.Add("new", other.Map["k"])` share the list when `other` is unplaced. A shared collection read through a generic slot (`GBox<int>.Items`) takes its type from that slot.
  - A constructor that copies a collection argument holding an unplaced object's Class entry (`new S([h.Cats[0]])`) shares that entry rather than refusing it, as the TypeScript runtime does.
  - A slot that lets go of a value another slot shares lets go of it alone. `f.Pet = null` leaves the other holder's `Pet`. Reassigning a shared collection slot (`h.Cats = []`, `Store.Cats = []`, `g.Grid[0] = [5]`, `g.Map["k"] = [5]`) gives that slot a new collection, and the other holder keeps the old one with its entries. Before, the write cleared or rewrote the value both slots held.
  - A Class field that lets go of an object (`w.One = null`, or `w.One = new Farm()`) leaves it the values it shares. After `f.Pet = c; g.Pet = c; w.One = f; w.One = null;`, `f.Pet`, `g.Pet` and `c` are still one cat, so `c.Lives = 3` shows through all three, and storing `f` once `g` is stored is refused as already owned. A value two of the object's own slots share stays one value too. Before, the let-go object and its locals moved to a copy of the cat while `g` kept the original, so later writes reached one side only.
  - A Class static that takes another object or null lets go of its default as a field does. After `var f = Store.F; Store.F = new Farm();`, `f` is unplaced, so `h.Grid.Add(f.Cats)` shares `f`'s list and a later `h.Grid[1] = []` leaves `f` its cat. It was refused as already owned, because the default stays the member's authored value and still read as placed.
  - An object the host holds, such as one a call returned and another call takes back, is placed. Storing it is refused when it holds a value a placed slot owns, as storing an unplaced object is. It was stored, so one value had two placed owners.
  - Storing an object is also refused when an unordered list it holds (`@settings(kind: .Unordered)`) has an entry another placed slot owns. The walk skipped those entries, so the entry got two placed owners.
  - Sharing one value among n objects costs O(n) in all, whether the objects keep it, let go of it (`f.Pet = null`, `f.Pet = new Cat()`), are stored and let go one at a time (`Store.A = f; Store.A = null;`), share it while other objects' entries are stored, or are reclaimed at the end of the call. Building 800, 1600 and 3200 farms that share one cat took 116, 301 and 684 ms, against 119, 340 and 534 ms with `.Clone()`. Storing and letting go each of them took 107, 400 and 457 ms, against 109, 217 and 502 ms with `.Clone()`.
  - A type parameter position in a stored collection takes its binding's nullability, so `GBox<int?>`'s `List<T> Items` holds null. Content compiled by the current CLI marks those positions required, which refused the null.
  - No API changes.
- Fixed: NeoScript reads a dialogue set (`Set<NeoDialogueReference>`) as the `Set<string>` of dialogue ids the compiler types it as, top level or nested in a `List` or `Dictionary`, as `neo test` does. `Lines is Set<string>` and `GetType()` now answer `True` and `Set<string>`, `(Set<string>)o` no longer fails with "Unable to cast object of type 'Set<NeoDialogueReference>' to type 'Set<string>'.", and `Lines.Add(id)` and `Lines.Remove(id)` no longer fail with "Reference selection id '…' is not a stored row of the reference's type." Generated C# still exposes `NeoDialogueReference` elements. No API changes.
- Fixed: a multi-select Enum nested in a collection reads as a `Set` of its options. A `List<Set<Mood>>` field tested as a `List<Mood>` (`o is List<Set<Mood>>` was `False`); it now matches `neo test`. No API changes.
- Fixed: a generic class argument that is a dialogue set or a multi-select Enum reads as the `Set` it is, for a stored row and for one constructed in script. `GetType()` on a `Box<Set<NeoDialogueReference>>` field read `Box<NeoDialogueReference>`, and `new Box<Set<Mood>>()` read `Box<Mood>`; they now read `Box<Set<string>>` and `Box<Set<Mood>>`, and `is` agrees, as in `neo test`. Inside `Outer<Set<NeoDialogueReference>>`, `typeof(T)` now reads `Set<string>` and `o is T` is `True` for a dialogue set. A row constructed in script now stamps a multi-select argument as the `Set` the web stamps. Rows stamped before still read as they did. No API changes.
- Fixed: a dialogue set that a class or interface declaration spells, as a base class's argument (`class DlgBox : MarkBox<Set<NeoDialogueReference>>`) or a listed or extended interface's (`class DlgHolder : IMark<Set<NeoDialogueReference>>`, `interface IDlg : IMark<Set<NeoDialogueReference>>`), reads as `Set<string>` in interface checks and calls, as in `neo test`. `o is IMark<Set<string>>` was `False` and `as` returned null, `(IMark<Set<string>>)o` failed with "Unable to cast object of type 'DlgHolder' to type 'IMark<Set<string>>'.", and `IMark<Set<string>> m = new DlgHolder(); m.Mark()` threw `NeoMissingInterfaceImplementationError`. A `DlgBox` row now answers `is MarkBox<Set<string>>` and `is IMark<Set<string>>` alike. A `Set<U>` whose `U` binds one `NeoDialogueReference` is not a dialogue set, so with `class MidPut<U> : PutBox<Set<U>>`, `new MidPut<NeoDialogueReference>()` is neither a `PutBox<Set<string>>` nor an `IPut<Set<string>>`, as in `neo test`. The same holds for `typeof(Set<U>)`, `GetType()` and `is` inside such a class or a generic function, whether `U` is inferred from a `List<NeoDialogueReference>` or given explicitly: `Set<U>` reads `Set<NeoDialogueReference>`, a value of it is not a `Set<string>`, and a dialogue set is not a `Set<U>`. No API changes.
- Fixed: storing a whole set in a multi-select Enum or a dialogue set member no longer fails with "Cannot set EnumMember … from RuntimeSet; expected String[]" (or `DialogueLookupMember`). `Value.Moods = s`, `Value.Lines = ["line.a"]`, `Value.MoodBoxed.Value = s` and `Value.MoodGrid.Add([Mood.Sad])` now store the set's option or dialogue ids, as in `neo test`. A set passed as a class's `T` closed to one (`class MoodPut : PutBox<Set<Mood>>`, then `MP.Put(s)` with `Held = x`) stores the same way, through the class or its interface, on a stored or a new row. No API changes.
- Fixed: `OnChanged` on a dialogue set, a multi-select Enum, or a `List` of either (`Lines.OnChanged += OnLines` with a `Set<string>` handler) no longer fails with "Observed member '…' no longer matches its compiled type." No API changes.
- A local collection written into a tuple field stays the field's element, as it does in a tuple added to a list: after `List<int> a = [1]; b.LP = (a, 1); a.Add(2);`, `b.LP.Item1.Count` is 2, also after a reload. Before, the field kept a copy and read 1, while the TypeScript runtime read 2. No API changes.
- A class value in a tuple's `object` element survives a rewrite of that tuple. After `b.OP = (x, 0); b.OP = (1, 0);`, `x` is still the `Item` it was and can go into another list. Before, the new box took `x`'s row, so `x.V` failed with "Cannot index into number with key 'V'". Writing the same value into that element again, as `b.OP = (x, 0); b.OP = (x, 1);`, keeps it. Before, it was refused as "already owned". No API changes.
- A stored instance whose constructor puts a class argument into a tuple loads again. With `class H { public (Item, int) P; public H(Item w) { P = (w, 0); } }` and `public static H X = new H(new Item());`, client creation failed with "P75 could not replay sparse instance ... is already owned by parent value ...". The same holds for a generic `G<Item>`'s `(T, int)` field, an `(object, int)` field, and a constructor that adds the argument to a `List<(Item, int)>`, a `List<Item>` or a dictionary entry. Replay puts the argument back where the stored instance holds it, as it already did for a class field. No API changes.
- A stored instance whose constructor passes its argument to a nested constructor that keeps it in a field loads again. With `class HI { public Item I; public HI(Item w) { I = w; } }` and `class CHI { public (HI, int) T; public CHI(Item w) { T = (new HI(w), 1); } }`, `public static CHI X = new CHI(new Item());` failed client creation with "P75 could not replay sparse instance ... is already owned by parent value ...". A replayed field write now puts a class value the replaying instance already owns back in its own row, as a replayed list or dictionary write does. Replay puts each such value back once; a constructor that places it twice is still refused "already owned", as its original construction was. No API changes.
- Overwriting a collection boxed in an `object` field or static lets the class values it held go. `m.O = [(x, 1)]; m.O = 1;` failed at the second write with "Value ... typeSource.path [\"0\"] isn't bound by its target." For a static, as `Sx.SO = [(x, 1)]; Sx.SO = 1;`, `x` was removed, so a later `c.Values.Add(x)` failed with "Class value ... is no longer stored." Both writes now succeed and `x` can go into another list. No API changes.
- A class value placed in a collection boxed in an `object` slot has the box as its owner: `c.Values.Add(x); m.O = [(x, 1)];` is refused with "already owned", as the TypeScript runtime refuses it. A boxed dictionary or boxed `(List<T>, int)` still accepts such a value (ryanbliss/neo-compose-dotnet#547). No API changes.
- Putting a class value that already has an owner into a boxed tuple, as `b.O = (x, 1); b.OL.Add((x, 2));`, is refused as a script error. The refusal was right, but it surfaced as an unexpected host exception that Unity logged. No API changes.

## [0.82.2] - 2026-12-01

- Fixed: C# reads an instance of a generic class, such as a `StatusEffect<int>`, through a type it derives from, such as its abstract base `StatusEffectBase`. A member, return value or list entry of the base type builds the closed construction (`StatusEffect<int>`) from the row's own type arguments. Through a base-typed member or return value it failed with "Cannot instantiate abstract generated type 'StatusEffectBase' without a concrete client type id.", and through a generic `StatusEffects<T>.Get` with "Native Function argument 'NSProperty result' could not be converted to StatusEffectBase." Existing generated code picks this up without a new `neo export`. No API changes.

## [0.82.1] - 2026-12-01

- Fixed: `x is T` and `x is T name`, with `T` a type parameter of the enclosing class, test against the type the receiver binds `T` to. They were always false, so `if (Effects.Index.Kind[effect.Kind] is T existing) { Effects.Remove(existing); }` never removed the old entry and a unique index later failed with "contains duplicate key(s)". A `T` that nothing binds matches any non-null value, as in the Compose runtime. No API changes.

## [0.82.0] - 2026-11-28

- Fixed: edit-mode loads no longer hang waiting for audio data. `NeoAssetDatabase.LoadDefaultAsync`, `PreloadAudioAsync`, and `NeoLoader` still request preloaded audio data in edit mode, but only wait for it in play mode. In edit mode a background-loading clip whose data was unloaded can stay `Loading` until play mode runs, so editor tooling such as the post-synchronize processor could wait forever. No API changes.

- A get-only interface property maps to a public member whose type converts to the property's by assignment, as the server's conformance check does: a reference reads through, a class converts to its base class or an interface it constructs, `int` widens to `float`, a value type fits its nullable form, and a type parameter converts through its constraints. Boxing still doesn't count, so an `int` member doesn't implement an `object` property. A `HeldItemAsset Asset { get; }` implemented by a generic base's `Reference<TAsset> Asset`, with `TAsset extends HeldItemAsset`, reads the field again. It failed with "'HoeTool' has no implementation for 'IHasHeldItem.Asset'." A property the interface can set still takes only its exact type.

- A `T?` declared on a project's own generic class or function is always nullable, as it was before P127: `Box<int>`'s `T? Value` is an `int?` and holds null, and a save holding null there loads. A `T?` on a system type parameter keeps C# 9's "T or default": `IEquatable<int>.Equals(T? other)` still takes an `int`. `NeoGeneratedTypesSupport.ClosedSlotRequired(TypeInfo, bool)` gains a `parameterId` argument, and `TypeBinding.AsNullableArgument()` a `forwardedParamId` argument, that tell the two apart.

- A field or static declared `T Val = default` (or `default(T)`) holds null when `T` is bound to a class or collection type, and a constructor body can then store its argument there: `new P<List<Cat>>(l).Val.Count` is 1. Before, constructing it failed with "'P.Val' is required and cannot store null." A tuple default does the same in each element typed by a type argument, as in `(T, int) P = default`. A static `T V = default` with `T` bound to a tuple holding a class, as in `(Cat, Mood)`, now constructs too, with null for the class and the first option for the enum. It failed with "'V.Item1' is required and cannot store null." Only a type parameter's initializer may leave null: a required slot of any other type still refuses a null in a payload.

- A static `List<T>` of a generic class closed with a nullable class, as in `Box<Cat?>.L.Add(null)`, takes a null entry. It failed with "'Box.L[0]' is required and cannot store null."

- A field declared `object? O = null` reads null. It failed with "Missing key 'O' on object".

- An entry or list taken from an object a write let go, as in `var c = w.Farm!.Cats[0]; w.Farm = null; h.Cats.Add(c)`, is copied into its new owner instead of refused with "already owned". Once that object is placed again, as in `w.Other = f`, it owns its entries again, and storing one elsewhere is refused.
  - The object's own fields are copied the same way: `var p = f.Pet!; w.Farm = null; h.Pet = p` stores a copy and `f.Pet` keeps its cat. It was refused with "already owned".
  - A collection replaced on that object, as in `var c = f.Cats; w.Farm = null; f.Cats = []`, keeps its old contents in `c` and is not placed with the object, so `w.Other = f; h.Cats.Add(c[0])` stores a copy. Before, `c` read the new empty list.
  - Taking a placed-again object out once more, with `RemoveAt`, `Remove`, `Clear` or by replacing its list or dictionary, lets it go again, so its entries are copied instead of refused. An object that was never let go still owns its entries after it is taken out.
  - A list taken from a let-go object and added to a live list belongs to that list, so storing its entry in another owner is refused. Before, it was stored.

- A constructor body that stores a `List` argument holding class rows in a field, such as `Val = v` with a `List<Cat>` parameter, constructs again, and the caller's list and the field stay one list. It used to fail with "Constructed field 'v[0]' … is already owned".

- NeoScript `is`, `as`, casts and function argument and return checks follow `IEnumerable<T>` and `IEnumerator<T>` variance, including nested sequences: a `List<List<Cat>>` is an `IEnumerable<IEnumerable<Pet>>`, while a value element such as `int` converts by identity only. A reference type argument's `?` is ignored, so `Box<string?>` is `Box<string>`; `Box<int?>` and `Box<int>` stay distinct.

- A collection read from an `IEnumerable<IEnumerable<T>>` keeps its element type, so passing it on, returning it or testing it with `is` accepts it as an `IEnumerable<T>`. This holds for `foreach`, a `GetEnumerator()` loop and a dictionary's values. Before, `is` answered false and a call or return wrapped the collection in a new sequence.

- A `List`, `Set` or `Dictionary` held as `object` or an `IEnumerable<T>` tests and casts by its own type, as the compiler converts it: a `List<Cat>` is a `List<Pet>` but not a `List<Dog>`, a `List<Pet>` is not a `List<Cat>`, and a `List<int>` is not a `List<float>` or a `List<int?>`. Nested lists and dictionary values follow the same rule. Adding a `Pet` through a `List<Cat>` seen as a `List<Pet>` isn't refused.

- A `List`, `Set` or `Dictionary` held as an `IEnumerable<T>` keeps its whole type, so it is only its own kind and key: a `List<int>` held as `IEnumerable<int>` is not a `Set<int>`, and a `Dictionary<string, Cat>` is not a `Dictionary<Weather, Cat>`. A multi-select Lookup counts as the `Set` it reads as. That type is also what `GetType()`, `ToString()`, interpolation and a refused cast report (`Unable to cast object of type 'List<Cat>' to type 'List<Dog>'.`), and `Equals` and `GetHashCode` treat the collection as itself, as they do when it is held by its own type. Before, the List tested and cast as a `Set`, `GetType()` and `ToString()` threw, `Equals` answered false against the same list held as its own type, and a refused cast named `System.Object`.

- A stored collection keeps its own type inside the script, whether C# passes it to an `IEnumerable<T>` parameter or the script reaches it through a generic `T` or `object`. This covers list, set, dictionary, multi-select Lookup and enum set views, such as a `NeoReadOnlySet<int>` or a `NeoReadOnlyEnumSet<Mood>`, and a generic class's `List<T>` field, which takes its owner's type arguments: the set is a `Set<int>` and not a `List<int>`, a `List<Cat>` passed as `IEnumerable<Pet>` is a `List<Cat>`, not a `List<Dog>`, and a `Box<Cat>`'s `List<T>` is a `List<Cat>`, not a `List<int>`. Before, `GetType()` threw and `is` matched any `List` or `Set`.

- A collection gets its type when it comes into existence, and every later conversion keeps it. That covers a literal, any built-in that returns a `List`, `Set` or `Dictionary` (`Where`, `Select`, `Keys`, `Values`, `Split`, `ToList`, `ToSet`, `ToDictionary`, `GroupBy`), and a collection read from a field, entry or generic class's static list, also after the field is reassigned or the entry removed. A `List<Cat>` returned through a covariant interface or delegate, such as an `IGet<IEnumerable<Pet>>`, still tests and names itself as a `List<Cat>`. A set of references nested in a stored collection, such as a `List<Set<Reference<Cat>>>`, passes as an `IEnumerable<Set<Reference<Cat>>>`. Before, `GetType()` threw and the nested set was refused.

- A class can implement an interface over a `Set`, such as `IGet<Set<Cat>>` or `IGet<List<Set<Cat>>>`. Before, it was refused because its return type did not match the interface declaration.

- A collection held as an `IEnumerable<T>` is the same object as that collection converted to `object`: `object.ReferenceEquals` and `==` on `object` answer true, also after the list grows. Before, both answered false.

- `IEnumerable<T>` and `IEnumerator<T>` variance is built in, so a project whose export omits those two interfaces still converts a `List<Cat>` or `IEnumerable<Cat>` to `IEnumerable<Pet>`. Before, such a project converted by identity only, and a nested `IEnumerable<IEnumerable<Cat>>` check failed with a missing-key error.

- Read a forwarded nullable type argument (`Box<U?>` inside `Holder<U>`). Open type bindings take an optional `nullable: true`, and `TypeBinding.Open` gains a `nullable` parameter. A save holding null in `B.Value` now loads under `Holder<Item>` and `Holder<int>`, since an authored `U?` is always nullable.

- NeoScript reads an optional field that declares no default as null when its row omits it, as the TypeScript runtime does, such as a `Box<int?>`'s `T Value`. Before, the read failed with `Missing key 'Value' on object`. A required field, or a field of a partial payload, still fails.

- Match generic interface method parameters by their position during declaration dispatch, including nested collection and return types.

- Explain invalid operator declarations, duplicate interface signatures and interface dispatch failures in NeoScript terms, without C# compiler codes or copied compiler messages.

- Preserve the reflected host comparer factory in stripped players. Add shared Mono/player coverage for stored comparers and tuple boxes, generated comparer bridges and interface bodies, and generic statics.

- Dispatch inherited system function forwarders through the evaluator, including nongeneric comparer bridges to authored overrides. Support CLR tuple boxes and Type crossings with single-element structural rests and nested rests for eight or more elements.

- Refresh generated APIs and HelloWorld for P127: mapped CLR interfaces and comparer bridges, authored object overrides, operators, out parameters, default interface bodies, generic statics and actions, arity-overloaded names, and variance. Authored stored-collection comparers return their generated CLR implementation when registered.

- Add construction-aware generated static bindings, cached static function/property nodes, and direct interface body invocation with closed type arguments. Generated generic class type arguments now map to their constructed NeoScript types.
- Add `NeoOutArgument` for generated out parameters and native handlers. Generated out cells are assigned only after normal completion.
- Add generated interface/comparer slot APIs for fields, statics and collection entries. Built-in comparers read from storage or returned by NeoScript call back into the evaluator and retain their CLR adapter identity.
- Convert generated function and property results for `Type`, boxed primitives, generated class wrappers, collections and erased interfaces to CLR values; accept CLR `NumberStyles` arguments. Add `NeoDigitShapesOptions` for stored option ids and localization.

- Generated class values override CLR `Equals(object)`, `GetHashCode()` and `ToString()` through NeoScript virtual dispatch, including authored overrides and row identity defaults.

- Require NeoScript compiler revision 20 for P127 interface, generic math, boxing, comparer and globalization semantics. Revision 19 belongs to the earlier main recompile; older compiled bodies must be regenerated.

- Number `NeoPlayDirection` and `NeoSpriteMaskInteraction` options from zero in declaration order. Their old hashed integer values change. Undeclared generated enum options now use the same deterministic negative FNV-1a numbers as NeoScript. Colliding orphan ids share a CLR value and reverse conversion retains the first id read.

- Resolve declared dictionary entry payloads when checking function arguments, including cultures and number formats added in a previous execution.

- Allow evaluator list-index assignments of declared and boxed object payloads, including stored cultures and number formats. Invalid NativeDigits lengths still refuse at the assignment.

- Publish NeoScript culture and number-format mutations at the end of the outer execution, including every stored alias and collection entry.
- Refuse explicit stores when a retained NativeDigits list no longer has ten entries. Other property setters remain valid while that list has the wrong length. Deferred saves retain the slot's last valid payload until the list is repaired. Resolve the pattern-16 backing field only when that value is reloaded.

- Evaluate `CultureInfo` and `NumberFormatInfo` constructors, properties, setters, cloning and provider resolution. Setter checks run in the specified order; Unity retains its invariant ISO name, culture hash and `CurrencyNegativePattern = 16` refusal.
- Report the CLR full names and namespace for culture and number-format types. Decode integer-shaped JSON float literals beyond Int64 without a host conversion error.
- Read stored cultures and number formats as CLR instances with stable slot identity. Property writes through aliases persist and notify; retained `NativeDigits` list mutations survive storage and reload. Refuse read-only culture payloads containing writable number formats.
- Preserve C# cultures and number formats across `object` and `IFormatProvider` boundaries, and invoke custom C# format providers. Named C# cultures use CLR equality and throw `NeoNotSupportedError` when stored, identifying the slot and culture.
- Use the shared invariant Unicode casing table for NeoScript `ToUpper()` and `ToLower()`, including supplementary characters and lone surrogates.
- Format numeric primitives, vectors and colors with the supplied provider, resolving it independently for each component. `string.ToString(provider)` returns the string without calling the provider.
- Route legacy numeric `textOp` format, parse and try-parse operations through the globalization formatter and parser, including custom formats, default number styles and their error classes.
- Accept every shared Unicode decimal-digit run in `NativeDigits` setters, including digits Unity's Unicode version does not recognize. Group-size setters accept evaluator integer lists; grouped formatting avoids per-digit string allocations.

- Bind closure targets when created and cache capture-free lambdas and static method groups by their declaring construction and closed signature. Preserve a delegate’s created type through variance conversions; static initializers keep uncached method-group conversions.
- Invoke primitive member-static method groups, including parsing overloads, through their canonical signatures.
- Store primitive boxes in interface slots, keep stored Type values interned, and preserve null-conditional collection comparer access.
- Close stored Set entry types through their generic owner and cache generic equality operand bindings per frame.

- Refresh stored comparer indexes and localized tuple values when the active locale or loaded translations change. Keep bounded lookup membership on its existing index.

- Evaluate typed default and authored equality/comparison contracts with per-schema selection caches. Equality queries and set/dictionary constructors retain their comparers and hash entries once per insertion.
- Sort lists, ordered queries and Min/Max by the P127 ordering rules, including nulls, NaN, ranges, stable ties and comparer failures.
- Lifted `<`, `<=`, `>` and `>=` return false when either operand is null; previously they threw.
- Empty `Min`, `Max` and `Average` throw "Sequence contains no elements" for non-nullable value types and return null for reference and nullable results.
- Enumerate Sets and Dictionaries in insertion order on every path. Removing and then adding an entry appends it, instead of reusing its former enumeration position.
- Convert evaluator dictionaries to C# snapshots at native-call and generated-reader boundaries, resolving stored entries and nested Sets while retaining entry order.
- Compare delegates by their closed callable and target identity, including closures and built-in method groups. Action listener addition and removal use the same equality.
- Load and store default, reference, set and Create comparer payloads in object and interface slots and collection metadata. Validate stored delegates and preserve their closed constructions. Stored equality indexes preserve duplicate rows and first-match lookup, and invalidate on entry or comparer writes. C# set and dictionary wrappers share those indexes and expose their stored comparer through `Comparer`.
- Preserve dictionary constructor evaluation order, enum-key errors, reference entries and key spelling. Dictionary key membership uses the stored comparer; default comparers leave no stored metadata. Collection fields enforce comparer ownership during construction and Save reload.
- Support structural tuple comparison and hashing through long tuple Rest values.

- Preserve the original NeoScript error as `InnerError` when an ordering comparer throws.
- Track generated wrappers and escaped object graphs by reference identity without calling authored equality or hashing.

- Explicitly unbox int and enum values through their shared Int32 representation for non-nullable int or enum targets. Nullable targets and type tests still require the exact boxed type.

- Cast and enum argument errors use CLR names for primitives, `object`, `Enum`, `ValueType`, `NumberStyles`/`DigitShapes`, tuples and nullable values. Collections, system interfaces and user types keep their NeoScript names.

- Evaluate user operators through their selected static or interface member, with ordered `let` bindings for short-circuit operators. Reject malformed stored operators with the compiler contract's declaration, containing-type, pair and checked-operator rules.
- Dispatch primitive interface calls and method groups through cached canonical signatures, including numeric default interface bodies, parsing, conversion hooks and checked arithmetic. Primitive reflection uses the conformance table's order.
- Dispatch `object` overrides by their canonical member keys, including sparse NeoScript overrides of native members. Tuple Equals, comparison, hashing and structural comparer calls use their element types; tuple == retains per-element operator equality; class default comparers dispatch IEquatable<T> and IComparable<T> before object fallback.
- Load numeric `NumberStyles` defaults and flags. Support the minted error classes and `NeoError.InnerError`, preserving the same cached type-initialization error and cause on later access.
- Add `LetPointer`, `PrimitiveMemberPointer` and `ObjectMemberPointer.dispatch`; `"base"` invokes the inherited object implementation without redispatching. Primitive `GetFormat` entries return their number-format provider.

- Passing null to a non-nullable reference parameter throws `NeoNullReferenceError`, naming the function or constructor and parameter, including member delegates and base constructor calls.

- Capture detached objects in declaration-default lambdas, reject malformed class overload keys, and include staticness in stored interface signature identities.

- When two inherited functions implement one interface function, select the declaration and virtual slot that runs, including static twins and overrides that reuse a base slot.

- Validate generic overrides through open base-parameter forwards, including nested parameter and return types. Extend B4 parity coverage to inherited overload collisions, more-specific overload selection, static hiding and target-typed `default!`.

- Extend B4 parity coverage to interface static read-only fields, sibling static initializers, per-construction interface statics and closed generic static method groups.

- Load static read-only fields and get-only auto-property storage, including interface-owned storage. Initialize generic static values separately per construction and reject later binding or value writes.

- Interface overloads map by name, staticness and closed parameter identity, including parameter modes and method type parameter positions. Nullable reference annotations do not change that identity.
- Virtual interface implementations dispatch through their own overload slot key, including overrides declared past a nearer non-matching base.
- Index each class's own overloads once per schema cache and cache each closed interface mapping. Class calls use the indexed merged schema on a cold dispatch.
- Declaration-default lambdas capture the instance being constructed, including fallback lambdas invoked immediately by a static helper; the initializer itself retains its static frame.
- Refuse malformed interface overload keys, non-explicit property or field overload keys and duplicate interface function parameter identities when loading project records.
- Run the B4 overload, hiding, most-derived lookup, static-frame and method-group parity fixture in the SDK.

- Interface calls select the class's direct, virtual or explicit implementation for the requested closed interface construction.
- Implicit interface implementations match the closed parameter, result and property types when a class implements several constructions of the same interface.
- Interface defaults select the most specific override for each construction and run with the construction the class implements, including calls through a variant interface.
- Static abstract and virtual interface members resolve through a constrained type parameter for calls, property access and method groups.
- Interface getters, setters and `init` accessors resolve independently and respect each accessor's accessibility.
- Class auto-properties support separate getter, setter and `init` accessors.
- Declared-constructor object initializer assignments run their setters in source order.
- Bodied property overrides retain the inherited field or auto-property's storage; `base.V` reads and writes use the selected base accessor or backing slot.
- Interface and delegate casts, `is` and `as` use reference-type variance while keeping value-type arguments invariant.
- Generic class and interface statics keep separate state for each closed construction, including inherited statics.
- Generic static initializers run in declaration order in their owner's scope; an earlier initializer's write does not suppress a later field initializer or get lost at publication.
- Each closed construction gets fresh mutable initializer values, including collections assigned by a constructor.
- Recursive generic static initialization reads current or default values.
- A failed generic static construction keeps throwing the same type-initialization failure, catchable as `NeoError`.
- Loading a partially saved static construction initializes fields the save lacks while preserving restored fields.
- Generic static values survive save round-trips and client reloads.
- Construction-specific external save changes and reverse patches update the matching static binding.
- Static change listeners notify once per changed construction in a dispatch batch; initialization and in-place collection edits do not notify.
- Same-owner static change handlers run in the construction that changed.
- Static change listener subscriptions remain in memory and are not restored from a save.
- Saved closures retain their source `site` and `NeoDelegateValue.declaringConstruction`, so a closure stored in a Save field uses its original generic construction after reload.
- Stored null guards use the closed binding's requirement for `T` slots; `T?` slots remain nullable when bound to reference types.
- Null writes into nested stored collections report the full member path, such as `NestedListK.L[0][0]`; host list and dictionary writes throw `ArgumentNullException` with that path and `ParamName` equal to `"value"`.
- Duplicate static-construction save entries report the member label: `Save holds two entries for static 'Box<T>.Shared' of construction 'Box<int>'.`
- Function generic constraints accept nullable class, interface and general Enum constraints; a specific enum constraint remains non-nullable.
- Add `InterfaceMember.id` and `InterfaceMemberRef` with `interfaceId`, `memberId` and `arguments` to identify an interface declaration and its construction in exported IR.
- Add `interfaceMember`, `direct` and `staticConstruction` to `CallFunctionPointer`, `CallGetterPointer` and `MemberTargetPointer` for construction-aware dispatch.
- Add `MemberTargetPointer.typeArguments` to retain method generic arguments in a method group.
- Add `StaticMemberPointer.staticConstruction` and `CallReceiver.staticConstruction` to address a static on a closed generic construction.
- Add `TypeParameterStaticPointer` with `typeParameter`, `interfaceMember` and `operation`, and `TypeParameterStaticOperation` with `kind`, `args`, `typeArguments`, `callSiteId` and `delegateType`, for static interface operations through a type parameter.
- Add `ChangeListenerTarget.kind`; `"static"` selects an ownerless static listener target, and an absent kind retains an instance target.
- Add `DelegateClosurePointer.site` to preserve a compiled closure's source identity.



- Stored null writes to existing scalar fields use the same required-value guard as planned field and collection writes. Synthetic write descriptors preserve required types, so list indexer writes also reject null entries.

- Switch-expression arms and object initializers preserve writes to enclosing locals, including failed guards, out arguments and writes before an exception. Arm bindings and initializer receivers stay local. Switch type-pattern bindings now unbox values through the same path as `is` patterns.

- Tuple constructor arguments decode in the replay context, preserving nested Set, List and Dictionary payloads and boxed element types. Nested stored collections resolve their entries before constructor provenance is recorded, so serialized Save replay retains their values and constructed roots. Virtual replay follows a box's held type to retain and remap its nested payload rows, including boxed Sets, nested boxed tuples and nullable Set entries.

- Constructor aggregate arguments retain boxed entries and repeated box identity through serialized Save replay. Constructor-only tuples decode with their declared element types, including `object` and null reference elements. Set arguments spelled as unbound Lookup in IR store and retain their row graphs; bound selections keep their existing semantics.

- Stored constructor replay preserves a boxed argument's row and nested tuple/collection graph through the existing destination-aware import, including replacement of an earlier scalar box. Tuple boxes now follow the same replay ownership checks as boxed collections.

- Object, Type and authored instance methods evaluate the receiver before arguments and evaluate an ordinary null receiver's arguments before throwing. Optional null calls skip arguments. Ordinary property access on a null receiver throws before running its getter.
- Reassigning a tuple box to its owning slot preserves nested collection aliases at their existing tuple positions, including nested boxes. Moving an owned collection to another slot or tuple position is still refused atomically.
- Built-in generic parameters retain their definition and position in reflected constructions and use their declared names. Unconstrained List, Set and Dictionary parameters report `object` as their base and no interfaces.
- Boxed collections retain their element type and payload when converted to `IEnumerable`, including interface patterns. Impossible value-box sequence and authored-interface tests return false; primitive interface conformance uses the canonical system interfaces.
- Type reflection returns no interfaces for nullable and opaque types, exposes collections' existing `IEnumerable` contract, and reports interfaces as subclasses of `object`. Open types never match runtime instances.

- Floating-vector construction accepts NaN and infinity, so component equality follows Unity even for nonfinite inputs. Integer vectors still require finite integer components.
- Stored Set keys for boxed values, Type values and comparer payloads use the same canonical binding JSON as Compose, cached per binding.

- NeoScript `out` argument IR captures a writable location without reading it. NSFunction and constructor parameters alias that location, so assignments are visible immediately and survive a later exception; discards use private cells. Tuple-element targets rebuild the current root tuple and preserve sibling writes, including nested and forwarded aliases. An `out var` declared in a condition remains in its caller scope.
- Constructor out positions persist only `{ "out": true }`. Replay allocates a fresh transient slot initialized to the closed parameter type's default, runs the constructor, and discards the output. Invalid markers are refused at the declared parameter position.
- Stored boxes passed to constructors keep their existing argument row instead of creating another box row.
- A stored sprite without a slice index keeps its plain file name in NeoScript text. An explicit slice zero still prints the `_0` suffix. Sprite copies and JSON preserve whether the slice was omitted; asset access continues to use zero for an omitted slice.
- Calls reject non-null stored defaults on `object`, `ValueType`, `Enum` and interface parameters, naming the callable, parameter and declared type. `= default` on a generic parameter still uses its closed binding's default.

- Requires Unity export schema 47 and the matching CLI release. That CLI release must require this SDK version.
- Breaking save shape: `staticBindings` keys only plain member ids. Each closed construction of a static on a generic class or interface is an entry of the new `staticConstructions` array, `{ memberId, construction, value }`, where `construction` is the closed Class or Interface type binding and a null `value` is the tombstone. The SDK keeps these entries through load, save and external apply and binds each closed construction separately. A save is refused when a `staticBindings` key contains `<`, or a construction has no member id, doesn't name a closed Class or Interface, leaves a type parameter unbound, holds a nullable reference type argument, names a class other than the member's class, or repeats a member and construction pair. The C# type is `NeoStaticConstruction`.
- Static constructions sync as `static-construction` game-save records. Each record has a server-minted id and data `{ memberId, construction, valueId }`; the SDK loads and deletes them by record id and treats one member and construction pair as one entry. The save changes `static-binding.set` and `static-binding.restore-to-authored` take an optional `construction`, the closed Class or Interface type binding, which targets that construction instead of the plain static. The C# field is `construction` on `GameSaveStaticBindingSetChange` and `GameSaveStaticBindingRestoreToAuthoredChange`. A chunked create that repeats a member and construction pair is refused.
- Breaking: saves are written at format revision 3, and this SDK reads only revision 3 saves. Older SDKs refuse to load them, and this SDK refuses an older save with `NeoUnsupportedSaveFormatException`, naming its revision, rather than upgrading it; delete the save to start a new one. A revision-3 save holding an int, or a `Vector2Int` or `Vector3Int` component, outside the int range, or a null in a non-nullable slot, is refused too. A refused load throws `NeoUnsupportedSaveFormatException`, a refused partition load or external apply throws the new `NeoSaveValueRefusedException`, and neither changes anything.
- Ints have no negative zero: an Int slot's stored `-0` reads as `0`, and int arithmetic and `Vector2Int`/`Vector3Int` components give `0`.
- Floats persist exactly, including `NaN`, `Infinity`, `-Infinity` and `-0`, which are stored as strings. Float captures in saved closures read back as floats.
- Decimal `+`, `-`, `*`, `/` and `%` keep a 96-bit coefficient: a result that needs more digits rounds half-to-even by lowering its scale, and only a result whose integer part doesn't fit overflows. Stored decimals accept any coefficient below 2^96.
- Decimal negative zero keeps its sign and scale (`-0.00`). `Math.Min` of two equal decimals returns the second, as `decimal.Min` does.
- Decimal overflow now raises `NeoOverflowError` (which falls back to `NeoArithmeticError`) with the message "Value was either too large or too small for a Decimal.", matching the TypeScript runtime. Decimal division by zero raises `NeoDivideByZeroError` (which also falls back to `NeoArithmeticError`).
- Breaking: `GenericParamDeclaration.constraint` and `FunctionGenericParam.constraint` are removed. Use `constraints` (`List<GenericParamConstraint>` and `TypeInfo[]`), since a type parameter can have several constraints.
- Breaking: `NeoSchemaClass.implementsInterfaceIds` and `implementsInterfaceArguments` are removed. Use `implementsInterfaces`.
- Breaking: `Interface.extendsInterfaceIds` and `extendsInterfaceArguments` are removed. Use `extendsInterfaces`.
- Breaking: `NeoGenericResolution.ComputeGenericBindingsStamp`, `StampGenericBindings` and `ResolveContextEnv` are removed. The SDK now writes each row's stamp and `typeSource` when it places the row, so callers no longer stamp collection rows. To read a type parameter environment, use `NeoGenericResolution.BindingEnv` or `SubstitutedMemberEnv`.
- Breaking: `DecimalDivisionByZeroException` is removed. `NeoDecimalMath.Add`, `Subtract`, `Multiply` and `Divide(a, b, digits)` now throw `NSGetterRuntimeError` on overflow or division by zero instead of `DecimalOverflowException` or `DecimalDivisionByZeroException`. Host code that catches those around these calls must catch `NSGetterRuntimeError`. New `NeoDecimalMath.Divide(a, b)`, `Remainder` and `MultiplyAddEstimate` compute NeoScript's decimal `/`, `%` and `MultiplyAddEstimate`.
- Decimal `Average` now returns the sum divided by the count with decimal division: `[12m, 13m].Average()` is `12.5`, not `12.500000000000000000000000000`.
- Float `/` and `%` by zero and float vector `Divide` by zero now raise `NeoDivideByZeroError` (which falls back to `NeoArithmeticError`) with their existing messages, as int division and the TypeScript runtime do. Before, they raised `NeoArithmeticError`.
- Boxed values in `object`, `ValueType`, `Enum` and system interface slots load, save, apply and clone. A box stores its payload the way a field of the held type stores it, with child rows under `type:{key}` members. A box payload in any other shape, a box that also names a `classId`, or a box its slot can't hold is refused when an export loads. `new object()` is stored with an `object` `valueType` and payload `{}`, and only an `object` slot can hold it. A `Reference<T>` box stores its target as an array of at most one id, as a `Reference<T>` field does; a bare id string is refused. A boxed `int` must store a whole number in the int32 range. A box that isn't a whole number fails with "must store an integer."; one outside int32 fails with "must fit in an int32.". A boxed `Vector2Int` or `Vector3Int` field gets the same checks, e.g. `Vector2Int field "y" must fit in an int32, not 2147483648.`. Each position of a boxed tuple has its own member, `type:{tuple key}#{index}`, nested as `type:(int,(int,int))#1#0`, so a tuple can repeat an element type, such as `(int,int)`. A position id resolves by minting its root tuple key. An out-of-range or non-canonical position, such as `#2`, `#00` or `type:int#0`, resolves to nothing.
- A box in a system interface slot must hold a type the slot's closed interface admits, type arguments included. Primitives, vectors, enums, tuples and culture values conform through P127 §8.1's table. `EqualityComparer<T>` and `Comparer<T>` implement `IEqualityComparer<T>` or `IComparer<T>` and the non-generic interface; `ReferenceEqualityComparer` implements `IEqualityComparer<object>` and `IEqualityComparer`, so it also fits an `IEqualityComparer<string>` slot. In a contravariant interface, an argument converts the way NeoScript converts types: through the class chain, through interfaces a class or interface implements with matching arguments, and through the table for a non-class type, so `EqualityComparer<IComparable<string>>` fits `IEqualityComparer<string>`. Class type arguments must match exactly. A delegate or action type argument is matched by its `NeoDelegate<...>` or `NeoAction<...>` key, so `EqualityComparer<NeoDelegate<int>>` fits an `IEqualityComparer<NeoDelegate<int>>` slot. A slot argument that forwards a type parameter resolves through the generic instance, collection or static construction the box sits under. When it can't be resolved, or names a type that can't be a type argument, the box is refused. Refusals use the server's wording and name the slot's interface, such as `holds 'string', which doesn't implement IComparable<int>.` A built-in collection is never stored in an interface slot, `IEnumerable<T>` included (P125). A value counts as one by its member's shape: a `List`, `Set` or `Dictionary`, or any multi-select enum, Lookup or dialogue Lookup, so a multi-select `NeoDialogueReference` is refused as a collection. A comparer in a class-typed slot must be closed over the slot's own type arguments. `NumberStyles` is recognized by its system enum id instead of its name.
- The owned row of a Set or Dictionary comparer is walked, saved and cloned with its collection. It must be a class row. A multi-select enum, Lookup or dialogue Lookup is a Set, so it can carry a comparer too.
- `Set<object>` entries key the way the TypeScript runtime keys them. A box keys by its runtime type key and payload. A value whose equality is identity (a collection, `new object()`, a `NumberFormatInfo`, a `Comparer<T>.Create` comparer) keys by its row, and every null keys the same, so a Set holds at most one null. Float entries, vector components and boxed floats decode their stored strings first: `-0` keys as `0` and every NaN keys the same. A single reference keys by its target id.
- `LogicCondition` and `LogicAction` gain `sourceFunctionId` and `sourceInline`, and `DialogueTextVariable` gains `sourceFunctionId`, `code` and `sourceInline`, read from fields the export already writes.
- An interface slot now refuses a class row that implements its interface with other type arguments, as the server does: `Holder.Slot can't hold a IntBox, because IntBox implements IContainer<int>, not IContainer<string>.` Host writes and `NeoGenericResolution.ConstructedSlotAccepts` check this. A slot argument that names a type parameter its context leaves open, at any depth, fits every implementer. A class slot with type arguments is judged by `ConstructedSlotAccepts` wherever the server judges one: a constructed row or constructor argument placed in it, its constructed default, and a host write into it, list and dictionary entries included. It applies the same rule, and reads the owner parameters a slot argument names through its context, so a `SeedBox : Box<Seed>` fits an open `HoldList<T>`'s `Box<List<T>> Listed`, and a `ListHolding<T> : Box<List<T>>` fits a `HoldList<Tool>`'s. Refusals use the server's wording, such as `Type "class-seed-box" is not admissible in constructed slot "ToolBoxed": class-argument signature mismatch for param "class-box-t" (arguments compare invariantly).` for a host write and `Cannot create a value of class "SeedBox" in constructed slot "Inner": …` for a default. Before, a host write into a class slot was checked only by class. As on the server, a slot whose argument names its owner's parameter, such as `Hold<T>`'s `Box<(T, Seed)> Pair`, reads that parameter through its owner, so a `Hold<Tool>`'s `Pair` row is a `Box<(Tool, Seed)>` whether or not its stamp says so. Before, the row was refused as open. An animation's child override entries still take a subclass of the target class, as on the server. Type-argument signatures now tell an `Object` type argument's narrowed type (`CultureInfo`, `Type` and the rest) and a dialogue Lookup's selection apart.
- A contravariant interface slot's argument now converts up the built-in hierarchy (`Enum` to `ValueType` to `object`; `Type`, `CultureInfo`, `NumberFormatInfo`, strings, classes and references to `object`) through the same conversion as every other argument, so `EqualityComparer<ValueType>` fits an `IEqualityComparer<Enum>` slot and `EqualityComparer<Enum>` doesn't fit `IEqualityComparer<ValueType>`. Value-type arguments still never vary. Nested reference nullability is ignored, so `EqualityComparer<IBox<string>>` fits `IEqualityComparer<Box<string?>>`.
- Generic substitution now carries an `Object` type argument's narrowed type and a multi-select enum or dialogue Lookup argument as the `Set` it is, instead of throwing or dropping the selection. Reference fit errors print types as the server does: type arguments, enum dictionary keys, tuples, `object` types and callables. Invariant type comparison now checks interface type arguments, `object` types, callable signatures and a type parameter's owner.
- An extension's type argument now satisfies its constraints through the same implicit conversion the server uses: a primitive, vector, enum or tuple satisfies an interface constraint the conformance table lists for it (`int`, `float`, `string` and `(int, string)` satisfy `IComparable<T>`, `Vector2` satisfies `IEquatable<T>`), and anything converts up the built-in hierarchy (`Enum` to `ValueType` to `object`). An enum satisfies `IComparable` but not `IComparable<T>`. Before, only classes and interfaces could satisfy an interface constraint.
- A class converts to a base class only with that base's type arguments: `Derived<int>` converts to `Base<int>` but not `Base<string>`, and `Derived2<T> : Derived<List<T>>` reaches `Base<List<T>>`. Classes are invariant, and a base named without type arguments still accepts any construction. This applies to extension constraints and to comparers held in a collection's comparer slot. Before, any subclass converted to any construction of its base. A nested `?` counts here, as on the server: `Derived<string?>` doesn't satisfy `T : Base<string>`, and a `SeedBox : Box<string?>` row doesn't fit a `Box<string>` Lookup.
- A reference to a class, interface or collection is no longer type-checked when NeoScript or the host reads or rebinds it, as in the TypeScript runtime: push and the compiler already judge its target. Before, the target row's slot had to have exactly the reference's type, so `Reference<PickaxeTool>(id: "v-held")` was refused when the row sat in an `InventoryItem` slot. A reference to a value, such as an `int` or a `Vector2`, is still checked exactly.
- `NeoMemberLookup.Add` and `IsSelectableId` judge a class row as the server does, by its closed type: its class, closed by the slot it's placed in. A `DerivedBox<T>` row placed in a `DerivedBox<Seed>` or `Box<Seed>` slot is a `DerivedBox<Seed>`, a `ListBox<T> : Box<List<T>>` row in a `Box<List<Seed>>` slot is a `ListBox<Seed>`, and a `SeedBox : Box<Seed>` row is a `SeedBox`, so both fit `Box<Seed>` but not `Box<Tool>`: "lookup member Tools target derived-row is DerivedBox<Seed>, but the member declares Box<Tool>. Point it at a Box<Tool> row." A row its slot doesn't close is judged by the type arguments it passes its bases, with its own type parameters inferred: each binds to the first type in its place. `DerivedPair<T, U> : Box<T>` fits any `Box`, `Weird<T> : Box<Tool>` fits only `Box<Tool>`, `ListBox<T> : Box<List<T>>` fits `Box<List<Seed>>` but not `Box<Seed>`, and `Twin<T> : Box2<T, T>` fits `Box2<Seed, Seed>` but not `Box2<Seed, Tool>`. Such a refusal names the row's class without type arguments: "lookup member Seeds target list-row is ListBox, but the member declares Box<Seed>. Point it at a Box<Seed> row." An interface Lookup selects a class row its interface closes or determines and that implements it with the Lookup's type arguments, and refuses any other in the server's words, such as "Holder.ToolHolders can't reference 'seed-box-row', because SeedBox implements IHolds<Seed>, not IHolds<Tool>."; before, it selected only rows in slots of exactly its type. The slot's type is read through the generic constructions that own the row, so in `Hold<T> { Box<(T, Seed)> Pair; }` a `Hold<Seed>`'s `Pair` row is a `Box<(Seed, Seed)>` and doesn't fit `Box<(Tool, Seed)>`. Type parameters are inferred only when the row's owners leave them open. A delegate a row passes its base unifies by its parameter and return types, so `Callback<T> : Box<NeoDelegate<T>(T)>` fits `Box<NeoDelegate<Seed>(Seed)>` but not `Box<NeoDelegate<Seed>(Tool)>`. A class slot with type arguments refuses a closed subclass whose type doesn't convert. A `Holding<D> : Box<D>` row in a `Box<Seed>` slot also closes its own `D`, so its `Hold<D> Held` row is a `Hold<Seed>`; before, an unstamped one threw "generic param … is unbound". Its own parameters close the same way through a base that wraps them, so a `ListBox<L> : Box<List<L>>` row in a `Box<List<Seed>>` slot, or in a `Hold<Seed>`'s `Box<List<T>> Listed`, closes `L` to `Seed`; a parameter the slot only gives a type naming another parameter stays open. Constructing that `Hold<Seed>`, reading its `Listed` row's members and upgrading an older save close `L` the same way; before, construction threw "Cannot create default class value for open generic class 'ListBox'", reading the row threw "Cannot substitute generic slot …: param … is unbound", and the upgrade left an out-of-range int typed by `L` unsaturated. Every other way to reach such a row reads its owner's parameters too: a stored row found by id or loaded with fields it omits, a list or dictionary entry, a tuple element, a method's receiver, a class default and a cloned default. So a stored `HoldList<Seed>` whose `ListHolding` row omits its fields loads, and a `HoldList<Tool>` default whose `Listed` holds a `ListHolding` constructs. Before, the stored row's omitted fields were unavailable, with an error logged, and the default threw "Cannot create default class value for open generic class 'ListHolding'". A type naming a parameter is read through the owner that closes it: an unstamped `Box` row in a `Hold<Tool>`'s `Box<(T, Seed)> Pair` is a `Box<(Tool, Seed)>` and constructs. An `ActionBox : Box<NeoAction<string?>>` row doesn't fit `Box<NeoAction<string>>`. A delegate or action type argument now compares by its full signature when a constructed slot admits a closed subclass; before, any two actions compared equal and reading a delegate or action argument's type threw.
- A generic class nested in another's type argument now reads its owner's closed parameters at every depth, as the server does. In `Nest<U> { Cell<List<U>> C = new(); }`, a `Nest<int>`'s `C` is a `Cell<List<int>>`, and its `Bag<T> Slot` is a `Bag<List<int>>`. This holds for defaults, cloned defaults, stored rows, constructor slots, field types, function signatures, and `new Bag<T>()` inside the nested class's methods. A nested construction stamps its own parameters and the owner parameters its arguments carry, so a stored row closes without its owner. A derived class constructed in a base slot fits the slot when its type arguments reach the slot's. Before, these threw "Cannot construct open generic class" or "generic param … is unbound".
- An extension's `Unknown` type argument now fails with "must be concrete.", as the server words it.
- A `float` declaration default stored as `"-0"` now reads as -0. Before, it lost its sign and read as 0. `"NaN"`, `"Infinity"` and `"-Infinity"` defaults already read correctly, including vector and color components.
- A static of a generic class or interface has its own state for each closed construction, so loading an export now refuses any stored binding to one: a Lookup collection or default, a Reference target, a class `@settings(target:)`, a variant folder or a dialogue binding that names the static, its initializer or a row inside it. Dialogue UI logic and inline code count as bindings, compiled bodies included; a reusable NeoFlow function does not. Host writes refuse the same targets: a Lookup's `Add` or `Set`, or a generated setter or static write of a Lookup field, list entry or dictionary entry, throws `Lookup 'Ref' targets value "box-items". Static 'Box<T>.Items' has state per closed construction, so only code can reference it.`
- New `NeoMemberObject` node for `object`, `ValueType`, `Enum`, `Type`, `CultureInfo` and `NumberFormatInfo` fields. Generated code reads it with `NeoGeneratedTypesSupport.ReadObjectValue` and writes it with `ObjectValue`, and member-wise factories take an `object` constructor argument (required or optional) through the same path. A field holds null, a class value, `new object()`, or a box of an `int`, `float`, `decimal`, `bool`, `string`, Unity vector, `Color`, `Sprite`, `AudioClip`, `NeoDialogueReference`, `NeoReference<T>`, generated enum, `ValueTuple` (`int?` elements included), list, set, dictionary, `NeoDelegate`, `Type`, invariant `CultureInfo`, `NumberFormatInfo` or built-in comparer. A generated enum reads back as its enum type, so it casts to `System.Enum` and `ValueType`. A boxed collection reads as a `NeoList`, `NeoSet`, `NeoEnumSet` or `NeoDictionary` view over its row, so writes through it persist. A view another field owns is refused, because only a `Reference` shares a collection. A `Type` reads back as the generated or CLR type it names. `EqualityComparer<T>.Default`, `Comparer<T>.Default`, the new `NeoReferenceEqualityComparer.Instance` and the new `NeoSetEqualityComparer<T>` read back as themselves. A stored `Create` comparer reads as a comparer that calls its delegates through NeoScript. Repeat reads of one stored box return the same object, and writing one object to two fields keeps it shared until the save reloads. A value with no NeoScript type is refused, naming the field and its C# type, e.g. `Object field 'Slot' can't store a long[], which has no NeoScript type.` A named culture is refused, e.g. `can't store culture 'fr-FR'; NeoScript has only the invariant culture.`
- `List<object>`, `Set<object>` and `Dictionary<K, object>` entries, and `object` tuple elements, store what an `object` field stores: null, a class value or a box. Entries read and write through `NeoList<object>`, `NeoSet<object>` and `NeoDictionary<K, object>`. A class value placed in one is imported as it is for a class field: copied from Asset or Save data, adopted from Session, and refused when another field owns it. A `Comparer<T>` or `IEqualityComparer<T>` written from C# must be built in or read from Neo data. Any other is refused, naming the slot and type: `Object field 'Other' can't store the C# comparer DescendingComparer; it stores only built-in comparers and comparers read from Neo data.`
- `NeoSet<T>.Add(null)` now returns false when the Set already holds a null, for any nullable entry type, and `Contains(null)` and `Remove(null)` find it. Before, each `Add(null)` added another null.
- Changes to a stored `CultureInfo` or `NumberFormatInfo` persist with the save, in a declared field or a box, whether C# wrote the object or read it. Reading a writable one through a Save or Session wrapper that inherits it, such as an Asset default, copies it into that store first, as a vector field write does, so a commit carries the change and the authored row keeps its own. A field with no row yet, holding its declaration's default culture, gets a row on that read. The copy raises no `OnChanged`. A commit marks every held culture whose state changed since it was stored, and so does reading the field again; that read raises `OnChanged` once per change. Read-only and Asset wrappers return a read-only copy (`CultureInfo.ReadOnly`), so writing it throws `InvalidOperationException`, as writing a vector through them does.
- Rows the SDK creates store where their type comes from (P127 §12.1) instead of a binding stamp. Only a binding node stamps: a class row in an `object`, interface or `Generic` slot, an animation child override row, a generic subclass whose slot can't spell its parameters, or an ownerless row. A nested container or a class row with its own parameters stores `typeSource`, either `{ valueId, path }` into the nearest binding node's stamp or a box's `valueType`, or `{ valueId?, type }` with its own type. Entry, element and value reads take one hop to that node and never climb further. A row a write creates is placed when the write stages it, before the commit, and a member default's root takes its default's `typeSource`. A row that stores neither its stamp nor its `typeSource` where one is required is refused: `Value "X" under member "Y" is missing typeSource.` `typeSource` round-trips through load, save, apply and clone, and a malformed `typeSource` is refused on load.
- A stored row of a class with type parameters, such as an unconstructed `Crate<C>`'s or one on an ownership cycle, is refused unless it stores its stamp or `typeSource`: `Class row "X" under member "Y" stores neither a stamp nor a typeSource.` Before, it loaded with those parameters open.
- Every row the SDK writes is placed (P127 §12.1). A null row needs no `typeSource`. A detached clone is placed where it's attached. A sparse instance's replayed rows are placed under the instance root, reading the fields its stored rows omit from the replay, including stored rows the replay dropped. An imported Session row that a construction re-places is committed after the construction publishes, since its `typeSource` may name a row the construction stages. An initializer's list entries are placed at their index. A collection with no member of its own reads its type from its origin. A constructed row's `constructorArgs` rows are placed under their constructor parameter's type, read through the row's environment as a field's are, so a class row passed to an interface or type-parameter parameter is a binding node. Only aggregate parameter types (class, interface, object, list, set, dictionary, tuple or a type parameter that closes to one) own rows. A literal collection argument previously stored inline JSON; it now stores a row with element rows, and tuple arguments also store rows with element rows. A non-null class, interface or object argument without a row is refused: `Constructor aggregate argument 'paramId' has no backing value row.` An inline row-valued stored argument is refused: `Value "X" stores constructor argument "paramId" inline, but its type stores a row.` Replay resolves constructor-only class bindings from `typeSource`. A row a write links into a field is placed by that field, never by a constructor argument naming the same row. A placed row naming a missing constructor, or one of another class, is refused. A row written to a closed slot that names one of its bases, or an interface it implements, stamps the parameters that slot determines (P113 §3.6).
- A write into a list or dictionary staged earlier in the same `NeoWriteBatch`, such as a `List<(int, int)>` entry of a new `List<List<(int, int)>>`, resolves its entry member from the batch. Before, it failed with "Unsupported write target type 'Tuple'". A tuple key in a nested `Set` is stamped with its closed tuple type.
- A tuple head in a type binding round-trips `names`, its element labels in order with `""` for an unlabeled element, omitted when there are none (P127 §12.1). Labels are outside type identity: `TypeBinding` equality and hashing ignore them. Stamps and declarations keep them, and a `TupleTypeInfo` read from such a binding spells them. A `typeSource`, a box's `valueType` and a `Type` payload carry none: the SDK drops them when it writes one, and refuses them in a stored one. A `names` list whose length differs from the tuple's, or that labels no element, is refused.
- A `T?` slot or signature type on a system type parameter closes over its binding alone (P127 §4.2). A reference-like binding makes it nullable, so NeoVariant's `Partial<TObject>? Overrides` and a `Money` binding's `T?` (`Money?`) admit null. A value-kind binding keeps its own nullability: `IEquatable<int>.Equals(T? other)` takes an `int`, and an `int?` binding stays nullable. Before, a `T?` slot took its binding's nullability. This applies to member substitution, class and method type parameters in signatures, and a binding member's NeoScript type.
- New `NeoGeneratedTypesSupport.ClosedSlotRequired<T>(NeoClient client, bool declaredNullable)` and `ClosedSlotRequired(TypeInfo bound, bool declaredNullable)` close a generic slot's requirement from its declaration (`T` or `T?`) and its binding (P127 §4.2): a `T` slot takes the binding's own requirement, and a `T?` slot is optional unless the binding is a required value type. `int?` is optional in either. Every SDK site that closes a slot's requirement uses it.
- Breaking: `NeoSequences.ElementType<T>(NeoClient client, bool? required, …)` is now `ElementType<T>(NeoClient client, bool declaredNullable, …)`. Pass true for a `T?` element slot and false for a `T` slot; the element's requirement closes through `ClosedSlotRequired`. Before, `required` was the element's own requirement and null kept `T`'s. Regenerate generated code.
- Refusals spell types as NeoScript does: `int`, `Box<int>`, `INumberBase<int>`, `(int, string)`, `object`. They no longer use internal forms such as `Int` or `class 'id'`.
- NeoScript evaluates P127's types core as the TypeScript runtime does. Boxing to `object`, `ValueType`, `Enum` or an interface makes a `NeoBox` of the value's type. Value-kind conversions create fresh boxes. Reference-like values retain payload identity, strings use value identity, and sprite/audio values use their asset id and sprite slice. `new object()` makes an empty box.
  - Unboxing, casts and `as` check the held type. Explicit casts can also unbox an int or enum to a non-nullable int or enum target. A wrong type fails with `Unable to cast object of type 'System.Int32' to type 'System.Single'.`, using the CLR and NeoScript naming rules above. Unboxing null fails with `Object reference not set to an instance of an object.`; `as` gives null instead. `is` on a box tests its held type.
  - `default(T)` gives its binding's default, and `typeof`, `GetType()` and the `Type` members (`Name`, `FullName`, `BaseType`, `GetInterfaces()`, `IsAssignableFrom` and the rest) work on interned `Type` values. GetInterfaces() on primitives, authored classes, interfaces, collections and open parameter constraints uses a schema-cached interface closure. Type names use NeoScript spelling, such as `List<int>`, `(int, string)` and `List<T>`.
  - Explicit conversions between `int`, `float`, `decimal` and enums follow P127: a float truncates, saturates and turns NaN into 0, and `checked` overflows. A decimal outside int fails with `Value was either too large or too small for an Int32.`. An int that numbers no enum option fails with `Unable to cast object of type 'System.Int32' to type 'Planet'.`; user enum names keep their NeoScript spelling.
  - `int` arithmetic wraps at 32 bits. `checked` arithmetic, `int.MinValue / -1` and `int.MinValue % -1` raise `NeoOverflowError`, which falls back to `NeoArithmeticError`.
  - `Equals`, `GetHashCode` and `ToString` on a class value run the class's most-derived override. Until `object.neo` links overrides, the override is found by name: `Equals` must take one `object` parameter and the others none, so `Equals(Note other)` is an overload and isn't called. Without an override, `Equals` compares identity, `GetHashCode` hashes the row id, and `ToString` prints the type name. A box runs its payload type's member. Tuple and delegate equality and hashing use their runtime contracts; collections and empty object boxes retain identity.
  - `++` and `--` used as values give their usual results: `i++` the old value, `++i` the new one, on locals, fields and list entries. `checked(++i)` overflows like `checked(i + 1)`.
  - Interpolation holes and string `+` operands print by NeoScript's formatting rules. A hole formats `int`, `float`, `decimal`, enums, vectors and `Color` with its format string (`{255:X4}` gives `00FF`), and alignment pads it (`{42,5}`). Everything else calls `ToString()`, including a class's override. `bool` prints `True`, `float` the shortest round trip (`0.1`), an enum its name, a class or collection its type name, and a vector `(1.00, 2.00)` through NeoScript's invariant float formatter. A direct ToString override keeps its null return; formatting turns that null into empty text. Null prints as an empty string. Before, concatenation printed JSON.
  - `ToString()` on a `Sprite` gives `"{Name} (UnityEngine.Sprite)"`, and on an `AudioClip` `"{Name} (UnityEngine.AudioClip)"`. A sprite slice's name is its file name without the extension, then `_` and the slice index.
  - An enum value's `Text()` gives its option's localized text, or the option id when the enum doesn't declare that option.
  - A parameter declared `= default` (`defaultValue: { default: true }`) that a call omits gets `default` of its type, closed in the callee: the receiver's and the call's type arguments for a function, and the instance's bindings for a constructor or a base call. `Fallback<int>()` gets 0 and `Fallback<string>()` null. Before, the SDK refused such a call as one it couldn't evaluate.
  - A box passed to an `object` constructor argument stores its box row and reads back as a box. Fresh boxed collections are adopted by object fields, entries, static slots and constructor arguments, preserving local aliases. A collection already owned elsewhere is refused with `Writing a boxed List<int> into Item would share a collection already owned by another slot. Call Clone() or use Reference.` The box row is the collection root and carries its closed held type; children use ordinary typed rows.
  - A generic function's `T` bound to a reference type admits null in its return and parameters, so `Zero<string>()` can return `default(T)`. Before, it failed with "Required return value of NSFunction 'Zero' cannot be null.".
- `object` fields hold NeoScript boxes, including static fields and fields with an initializer such as `public object Item = 3;`. A box NeoScript writes reads back in C# as its CLR value: `7`, a `Vector2`, `typeof(int)`, or an `object` for `new object()`. NeoScript reads a stored box as one box per row, and a field it wrote reads back as the box it wrote. Tuple-root boxes also adopt fresh nested collections and refuse children already owned elsewhere before publishing the write. A C# value passed to an `object` parameter or constructor argument is boxed, and weak caches scoped to the client preserve identity in both directions, including boxed CLR values and round trips. NeoScript reads and writes stored comparer boxes. Reading stored `CultureInfo` or `NumberFormatInfo` remains for P127 B7.
- Required stored writes reject null with `'{path}' is required and cannot store null.` Game C# receives `ArgumentNullException` with parameter `value`; NeoScript receives `NeoInvalidOperationError`. Null reference elements remain legal inside object-held collections.
- An enum's numeric values, its default and `(int)`/`(Enum)` conversions follow its authored option order. That order is the new `Json.Enum.OptionKeyOrder()`: the `optionKeyOrder` ids that name an option, then any others in natural key order, as the TypeScript `getEnumOptionKeyOrder` gives them. `optionKeyOrder` is now nullable, since exports may omit it.

## [0.81.13] - 2026-11-14

- Allocate less when a character turns or starts and stops walking. Animation segment tracks keep their value listeners across re-resolutions instead of resubscribing, reuse their frame scratch list, and cache their failure-report key. A memoized enum getter result no longer allocates an evaluation context, a reference lookup reuses its last `NeoReference` while the target is unchanged, and `NSGetterResult.error` formats a failed getter's message only when read. In Neowyn, each turn or walk/idle switch allocates 205 KB instead of 266 KB. No API changes.

## [0.81.12] - 2026-11-12

- Fixed: a generated getter, method, or static member that returns a class value no longer throws "NSProperty getter returned an asset-owned class value where a saved value was expected" when the value is authored data. The value's owner picks its view: a Save, Session, or User row reads writable when the class has a writable family, and an Asset row reads read-only. The class member and its explicit `IReadOnly*` implementation now return the same view, so a cast to `IReadOnly*` to dodge the throw is no longer needed. This covers nullable results, generic results, list entries, and stored members of a pending NeoScript temporary. Requires CLI 0.93.10; run `neo export` after upgrading. Generated code from an older CLI reports `Asset-owned class value '<id>', which needs a read-only factory` until it is regenerated.

```csharp
// Item.Art is typed in the writable family.
// Before: threw when Art is authored data. After: a read-only view.
Art art = item.Art;

// Before: the workaround read through the read-only interface.
IReadOnlyArt workaround = ((IReadOnlyItem)item).Art;
```

## [0.81.11] - 2026-11-11

- Reject a placement write only for an occupied object cell it introduced. Two objects that already overlap in the committed grid, such as stacked doors loaded from a save, no longer fail every unrelated `TrySpawn` in that grid. Root-link spawns into a layer that also has nested members are validated as an insertion again, instead of by rebuilding the whole grid.

## [0.81.10] - 2026-11-11

- Keep authored parents out of the save when NeoScript assigns a member that already has a row. Assigning a Session or Save field on an authored object, such as a door's queued sound flag, no longer copies the object into the save, so later project-default edits still reach existing saves.

## [0.81.9] - 2026-11-05

- Exclude detached objects retained only for temporary Session constructors from saved snapshots, while keeping them available to the live session. Prevents selling a used furnace from leaving detached furnace data that blocks the next load. Include omitted rows and listener changes in incremental cloud patches.

## [0.81.8] - 2026-11-04

- Preserve live getter dependencies while lifecycle departure snapshots are retained. Fixes newly transferred furnace ore staying in its slot at zero quantity when consumption runs in the same boundary as row removal.

## [0.81.7] - 2026-11-04

- Arm newly registered getter change listeners before subsequent lifecycle callbacks and effects run, so immediate consumption of a newly stored inventory stack notifies its quantity listener and clears the depleted slot. Preserve settled-state notifications and subscribing-script behavior.

## [0.81.6] - 2026-11-03

- Cache constructed Session objects in getter collection results, including dictionaries, sets, tuples, nested containers, and live constructed list fields, while preserving entry identity and dependency notifications. Release cached results when the client is disposed.

## [0.81.5] - 2026-11-03

- Preserve authored row identities when copying nested declaration defaults, so exported references resolve the same slot and value as direct member reads.

## [0.81.4] - 2026-11-01

- Preserve variant overrides for independently loaded children when restoring construction snapshots. Fixes saved dig spots keeping their old sprite on the first variant swap after startup.

## [0.81.3] - 2026-11-01

- Allow variants and animation keyframes to clear nullable class members, including Collider. Preserve required-member and write restrictions, and restore class values correctly during reverse animation playback.

## [0.81.2] - 2026-11-01

- Include captured NeoScript class/member names, source files, line/column positions, and callers in evaluator exception messages. Preserve the original authored error message for NeoScript catch handling and avoid duplicate diagnostic frames.

## [0.81.1] - 2026-11-01

- Restore localized string member reads as unformatted templates. Templates containing arguments or escaped braces remain available to their consumer, which supplies arguments through the existing localization formatting APIs. This fixes seed descriptions and loading saves containing plants without requiring game or save migrations.
- Verify nullable variant initialization and lookup argument short-circuiting against CLI-exported regression cases.

## [0.81.0] - 2026-10-30

- Materialize each virtual instance once (P130). Writes, restores, ownership changes and saves no longer rerun the constructor of an already materialized object. Its rows stay fixed and explicit writes overlay them. Restoring a field reveals the materialized value instead of recomputing it.
- Behavior change: a constructor default computed from mutable state keeps the value it captured at materialization. It no longer follows later changes to its inputs. To keep a value in sync, read the input in a getter or write the field explicitly.
- Behavior change: when a Save or User object is created, a value its construction computed from mutable Save, User or Session state is written into the save, so a reload restores it. After that it is an ordinary saved value. The read can be direct, through a local, or through a constructor argument. A literal written beside it stays sparse, and so does the object's row unless the read chose its class. A list or dictionary built from mutable reads saves with its entries, so its membership round-trips. Defaults built only from literals or Asset data are not written to saves.
- Load materializes each root once against the mounted project and persisted overrides, constructing referenced roots on demand. The fixed-point rebuild loop is gone, and a construction cycle reports its path (`Thing 'a' -> Payload 'b' -> Thing 'a'`).
- A replaced class row lingers in its root's materialization: reference reads refuse it while another row holds its slot, and a restore links it again.
- Switch variants without rerunning the receiver constructor. Classes with variants keep a snapshot of their construction output, and reselecting a variant restores it with the new layer applied.
- Live-apply and external field patches update only the affected slot. Only a change to a root's construction recipe (class, constructor, constructor arguments, variant row, or nullness), a new identity, or a store move rematerializes it.
- A stored row that replaces a virtual class row keeps the virtual children it does not override.
- Copy resolved instance defaults during `Clone()` without rerunning constructors, preserving mutable ownership, internal bindings, and external dependencies. Identity-seeded random defaults retain replay so saves reload consistently.
- Update only changed ownership indexes when moving an existing instance between stores.
- Remove whole-project schema, dialogue, and animation contract scans from ordinary loading. The SDK test harness retains these checks; runtime mutation and placement checks remain.
- Allow a NeoScript unordered-list removal followed by layer-link `TrySpawn` in the same pending write batch to transfer the existing object without cloning or changing its identity. Preserve placement rejection, retry, lifecycle callbacks, and removal tombstones across reloads.
- Avoid replaying unchanged constructor descendants during reparenting and storage promotion. Preserve descendant construction identities across repeated clones while retaining copied constructor arguments and reevaluating immutable defaults.

## [0.80.0] - 2026-10-26

- Add `NeoTile.GetObjects<T>`, `GetTile<T>`, and `GetTiles<T>` pattern queries with optional offsets. Tile queries share the object query implementation and use the tile's position in the owning grid, including its carrying object's position.
- Preserve pattern order, repeated object footprint matches, generic filtering, and tile layer precedence. Queries track origin movement and empty cells.
- Regenerate Unity exports with a CLI containing the new NeoTile declarations. Compiler revision 18 and Unity export schema 46 are unchanged.

## [0.79.2] - 2026-10-24

- Preserve class-list aliases through assignment and replacement, restore surviving field-handle provenance after sparse-owner replay, and keep dictionary self-assignment a no-op.
- Refresh computed field values and subscriptions after unordered list membership and indexed key changes, including newly added rows and nested reward updates.
- Reject incompatible Variant selections against an overridden field's effective target before changing stored values, including assignments through inherited generated wrappers.
- Resolve nested generic reference-set targets from their enclosing class rather than a collection owner.
- Preserve aliases and strict ownership when inserting nested collections. Keep early local collection References attached through field binding and replacement, and read generic collection References with their closed target types. Retain live ordinary aliases after removal with fresh Session identities, and reclaim unescaped retained graphs after the complete write commits.
- Read stored reference overrides according to the statically declared getter return type, preserving nested reference handles and identity.
- Resolve generic constructor arguments against stored type descriptors, preserving nested reference targets and the distinction between shared references and owned class entries. Ordinary expression type projection is unchanged.
- Accept compiler revision 18 exports, which distinguish structured field writes from dictionary entries. Preserve the SDK's existing strict Color and vector validation.
- Allow a trusted stored constructor replay to restore its owned argument into the same root slot while retaining strict ownership for other destinations.
- Preserve whole collection targets when declared constructors initialize single references from tracked runtime collections.
- Read references to constructed class roots through their effective class member, preserving identity. (#425)
- Preserve closed generic context in tuple factories, collection codecs, optional tuple writes, and tuple Set key comparisons. (#430)
- Requires matching compiler revision 18 exports and Unity export schema 46. This release adds no revision change or migration; regenerate exports with the matching CLI.

## [0.79.1] - 2026-10-22

- Fixed sparse constructor replay rejecting an inherited null default before a stored value or call-site initializer replaces it. Required fields still reject null after runtime construction finishes. This fixes existing and new Neowyn saves failing to load after a local mailbox export. (#412)
- Unity export schema remains 46 and compiler revision remains 17.
- Fixed stored string collection `Contains` and `IndexOf` comparing text with storage row IDs instead of string values. Localized text searches retain their read dependencies. (#356)
- Fixed vector and color hashing in sets and `Distinct`, including tuple keys containing these values. Equal components now produce equal hashes. (#358)
- Fixed local list aliases, parameters, and returned lists observing stale membership after mutation. Independent collection results keep distinct identities. (#361)
- Fixed local numeric sets retaining duplicate NaN values or failing to find and remove them. Ordinary expression equality and list searches retain their existing NaN behavior. (#362)
- Fixed mutations through indexed and force-unwrapped local collection receivers, including nested lists, dictionaries, and sets. (#363)
- Fixed appending to a grown local list after sorting restoring its old order. Aliases and helper calls now keep the sorted contents. (#369)
- Fixed sort comparators bypassing mutation and nested-sort guards by passing the same list through a helper or alias. (#364)
- Fixed local leaf-valued list assignment to instance and static fields losing shared identity. Replacing the field preserves the old local list; stored-source assignments retain their copy semantics. (#365)
- Fixed static collection assignment failing to materialize lists and sets, including class and nested entries. (#373)
- Fixed invalid substring ranges, numeric parse inputs, and number formats throwing `NeoInvalidOperationError` instead of `NeoArgumentError`, so typed catches match the TypeScript runtime. (#367)
- Fixed clearing or replacing owned class fields invalidating retained local instances. Retained instances remain readable and writable, saved rows are released, and explicit `Reference<T>` targets still expire. Temporary retained copies are reclaimed after evaluation unless returned. (#370)
- Class retention uses a fresh Session graph copy, including when earlier reads left cached aliases. In a 200-child stress case, clearing took about 10.4–10.6 ms versus 3.9–4.0 ms before the fix. Cost scales linearly with the retained graph.
- Fixed generic collection field assignments losing their closed type bindings. (#375)
- Fixed null membership and removal in stored nullable class lists. (#381)
- Fixed mutation of stored tuple collections by resolving the entry schema, including nested tuple elements. (#382)
- Fixed writes to generic collection entries losing destination type bindings. (#389)
- Fixed unordered-list insertion of composite entries by materializing their stored payloads. (#392)
- Fixed interface materialization rejecting newly constructed classes before they were stored. (#384)
- Fixed tuple string keys in sets, including localized text and translation collisions. (#388)
- Fixed generic tuple set keys losing their closed element bindings. (#397)
- Fixed captured tuple collection reads, equality, write-back, and C# returns observing stale contents. Appending through a captured tuple list stays linear. (#394)
- Fixed replacing tuples or collections deleting class instances still held by NeoScript variables. Retained instances stay usable, obsolete owned rows are released, and temporary copies are reclaimed unless they escape. (#390)

## [0.79.0] - 2026-10-19

- Added `IEnumerable<T>` and `IEnumerator<T>` bridges, lazy NeoScript generators, and upper-exclusive integer ranges. Collections provide independent cursors. Typed boundaries can acquire a cursor or collect its remaining values into a list; cursor interfaces cannot be stored.
- Added extension functions and computed properties, including generic and interface receivers. Generated C# 9 supports eligible function wrappers; C# 14 adds extension properties and interface/generic receivers. Both targets execute the same NeoScript bodies.
- Extensions on `IEnumerable<T>` apply to built-in collections with matching element types. Generator properties and enumerable-constrained extensions share the runtime sequence contract.
- Requires Unity export schema 46 and the matching CLI release. Upgrade CLI and SDK together, apply system-schema-22f5c828, and regenerate exports. Compiler revision remains 17.

## [0.78.0] - 2026-10-18

- Added P123 portable Math powers, logarithms, trigonometry, and scalar helpers, plus shared and independent NeoRandom streams with Value(), Range overloads, and a writable Seed property. `NeoClient.Random` exposes the shared stream to C#; separate clients remain independent. Stored content replays with isolated identity seeds.
- Fixed inherited schema merging to honor exported `schemaKeyOrder`, so constructor defaults draw in the same order as TypeScript.
- Requires the matching P123 CLI release for the additive math operations and the NeoRandom system class. Upgrade CLI and SDK together, and apply system-schema-3d8f9818 before using NeoRandom. Export schema remains 45 and compiler revision remains 17.

## [0.77.1] - 2026-10-18

- Fixed reference constructor arguments retaining temporary row IDs when replaying nested constructed values. References now point to the effective rows, including after save and reload. External references and ordinary string arguments retain their values.
- Unity export schema remains 45 and compiler revision remains 17.

## [0.77.0] - 2026-10-18

- Added P122 typed NeoError values, ordered typed catches, identity-preserving rethrow, and finally cleanup across synchronous and deferred execution. Runtime control failures remain noncatchable.
- Generated functions and properties expose `NeoScriptException.Error` as the concrete generated error wrapper. Register closed generic wrappers with `GenericError<int>.RegisterErrorFactory(client)` before host inspection. Construction follows ordinary class storage rules, and uncaught row-backed payloads remain readable.
- Unexpected native exceptions expose a fixed NeoHostError message to scripts and retain diagnostic details for the host.
- Requires Unity export schema 45. Upgrade the CLI and SDK together, then run `neo pull` and `neo export`. Compiler revision remains 17.
- Added shared parity coverage for P118 function overloads, including tuple arguments and typed errors.
- Fixed implicit listeners in nested object initializers resolving their enclosing receiver, including inherited generic handlers. Explicitly bound receivers keep their identity.
- Added P223 tuples, named and positional element access, nested destructuring, tuple lambda parameters, and dictionary iteration destructuring. Tuple positions are immutable; replace the whole value to change it.
- Generated C# APIs use native value tuples, including nested tuples and arities above seven. Stored tuple values, collection membership, callbacks, generic calls, and captured delegates share the NeoScript tuple contract.

```csharp
(int Row, int Col) position = actor.Position;
actor.Position = (position.Row + 1, position.Col);
```

## [0.76.0] - 2026-10-17

- Added P121 closed class families and exhaustive switch expressions with type patterns, bindings, and ordered guards. Closed classes use `NeoClassModifierKind.Closed` and are implicitly abstract.
- Fixed local assignments to detached class objects creating session rows before updating their fields.
- Added P120 parity coverage for inferred generic function calls, including forwarding, captured delegates, and once-only argument evaluation.
- Added P119 integer bitwise operators `~`, `&`, `|`, `^`, `<<`, `>>`, and `>>>`, including compound assignments. Operands normalize to signed int32, shift counts use their low five bits, and results match the web runtime. `-1 >>> 0` returns -1.
- Requires CLI 0.86.0 and Unity export schema 44. Run `neo pull` and `neo export` after upgrading both packages. Ordinary integer arithmetic is unchanged.

```neo
int packed = (region << 8) | (tile & 255);
packed &= ~2;
```

## [0.75.0] - 2026-10-17

Three NeoScript language additions ship together: the string library and number text (P115), vector math (P116), and collection aggregation and ordering (P117). Requires CLI 0.85.0, which exports schema 43; run `neo pull` and `neo export` after upgrading. Older exports must be re-exported.

NeoScript's string library and number text (P115). Exported bodies can call `Length`, `Substring`, `IndexOf`, `LastIndexOf`, `Split`, `PadLeft`, `PadRight`, `TrimStart`, `TrimEnd`, `string.Join`, `string.IsNullOrEmpty`, `string.IsNullOrWhiteSpace`, `int`/`float`/`decimal` `Parse` and `TryParse`, and `ToString(format)` with `D`, `F`, and `N` formats. Results match the web byte for byte: every member is ordinal and invariant, counts UTF-16 code units, and formats numbers from their exact value instead of the host's formatter.

```neo
List<string> parts = this.Text.Trim().Split(" ");
int quantity = int.TryParse(parts[1]) ?? 0;
return $"{slot.ToString("D3")} {price.ToString("N2")}";
```

- Fixed: `Trim` strips the same whitespace set on Mono, .NET, and the web.
- Added: NeoScript vector arithmetic, magnitudes, normalized vectors, directional constants, vector math functions, and `Color.Lerp` from P116.
- Changed: integer vector components retain NeoScript integer precision through construction, JSON, component writes, overlays, and arithmetic. `NeoVector2Value.x/y` and `NeoVector3Value.z` are now `double`, so C# code that assigns one to a `float` needs an explicit cast; Unity adapters convert explicitly to `float` or `int`.
- Fixed: local vector aliases observe component writes, matching the TypeScript runtime. Replacing a vector with an arithmetic result leaves previous aliases unchanged.
- Fixed: local list index assignments and vector compound targets evaluate their receiver and index once.
- Fixed: scalar and vector Min/Max preserve signed-zero ordering on Unity Mono.
- Added: collection reductions and ordering from P117. `Sum`, `Average`, `Min`, `Max`, `MinBy`, `MaxBy`, `Aggregate`, `GroupBy`, `ToDictionary`, `Distinct`, `Zip`, `ThenBy`/`ThenByDescending`, dictionary `Keys`/`Values`, and in-place `List.Sort` return the same results and failures as the web. A stored `Sort` keeps entry ids and publishes one reorder after every comparison succeeds, and blocks reentrant mutation through aliases.

```neo
public int TotalCurrency => this.CategorySales.Sum((income) => income.Currency);
```

## [0.74.3] - 2026-10-17

- Fixed: float bindings and collection searches apply float32 precision, and decimal collection searches, removal, and set membership compare numeric value without discarding display scale. Matches the numeric collection markers emitted by CLI 0.84.4.
- Fixed: dictionaries read and update entries named `Id`; class `Id` still returns the backing row identity.
- Fixed: enum set `First` and `FirstOrDefault` return enum values, and generic `Equals` compares current ordered set entries.
- Added: Unity runtime coverage for detached inherited collection views and constructed generic entries generated by CLI 0.84.4.

## [0.74.2] - 2026-10-17

- Fixed: a save written before a class gained a constructor loads its nested defaults again. For example, a furnace saved before `FurnaceStackData` took `durationMultiplier` used to log "Initializer 'EligibleIngredients' cannot resolve its declaring constructor scope before member initialization" and leave its inventories' `EligibleIngredients` empty. With no recorded arguments, those defaults read the constructor's parameter defaults, as they do on the web.
- Fixed: calling a constructor without a defaulted `float` parameter, such as `new EnergyFurnaceStackData(fuelNeeded: 2)` with `durationMultiplier = 1` omitted, no longer throws "Cannot set FloatMember … from Int64".

## [0.74.1] - 2026-10-17

- Fixed: an instance that relies on its class's default for a generic collection, such as a `ThreeFrameSpriteAnimationSegment` without its own `Frames`, no longer throws "Cannot substitute generic slot" on load. The default's entries close through the class that declares it, as they do on the web, and read that instance's constructor arguments. Existing exports need no re-export.

## [0.74.0] - 2026-10-17

`NeoObjectBase` and `NeoTile` gain `GetArea<T>()` (P114). It returns the nearest tile grid that owns the value, or null when no grid owns it or that grid isn't a `T`. Nested children, objects held in another object's field, and tiles in a nested layer link answer with their placed root's grid. A spawn, move, or removal earlier in the same NeoScript evaluation is visible to the call. A getter that calls it is recomputed only when the receiver or one of its owners changes, not when a neighbor spawns or despawns. Requires CLI 0.84.0; run `neo pull` and `neo export` after upgrading.

```csharp
// Generated on NeoObjectBase and NeoTile.
public T? GetArea<T>() where T : class, IReadOnlyNeoTileGrid;
public IReadOnlyNeoTileGrid? GetArea();
```

- Fixed: when a Save removes an authored row from its authored parent, grid queries on that row no longer answer with the old parent's grid.
- Improved: grid queries find an authored row's owner once instead of on every call. A cold `GetCell` over 1,000 placed objects drops from 18.6 ms to 11.5 ms.

## [0.73.0] - 2026-10-16

Interface members (P113). A member, collection element, or parameter can be typed by an interface, and its row holds any class that implements it. Generated C# types the slot by the interface. Requires CLI 0.83.0; run `neo pull` and `neo export` after upgrading.

```csharp
// Generated for `public IContainer<Seed>? Pouch;` and `public List<IContainer<Seed>> Racks = [];`.
public IContainer<Seed>? Pouch { get; set; }
public NeoList<IContainer<Seed>> Racks { get; }

// New: generated interfaces register a resolver, so a slot's row reads as the
// generated class that implements the interface.
public static class NeoInterfaceResolvers<I>
{
    public static void Register(NeoGeneratedTypesSupport.InterfaceResolver resolver);
}

// New on ClassMember: a Class member declares a class or an interface.
public bool TryGetDeclaredClassId(out string declaredClassId);
public bool TryGetInterfaceId(out string declaredInterfaceId);
```

- Writing a class that doesn't implement the slot's interface throws, naming the slot.
- `Clone()` and `is` work on interface-typed values.
- Variant and animation overrides that set an interface slot to another class replace the slot's row.
- A stored row that names another class where a declaration default placed one reads as a fresh construction of its own class, not as an override of the default.
- Breaking: `ClassMember.classId` is no longer public. An interface member has no declared class. Use `TryGetDeclaredClassId`.
- Breaking: `FunctionClassCloneInfo.schemaClassInfo` is a `TypeInfo`, since the receiver can be an interface.
- `GenericTypeInfo.ownerClassId` is nullable. A parameter an interface declares sets `ownerInterfaceId` instead.

## [0.72.1] - 2026-10-15

- Fixed: NeoScript variant equality now compares the target class, variant, and bound lookup row. Repeated reads of Base and named variants compare equal, including stored optional selections and references to variant members. Existing compiled projects need no re-export.

## [0.72.0] - 2026-10-15

`Reference<T>` works for any value type (P112). A class, interface, list, set, or dictionary reference is the handle, as before. Any other `T`, such as `Reference<int>`, names another member's slot and generates as `NeoReference<T>`. Requires CLI 0.82.0; run `neo pull` and `neo export` after upgrading.

```csharp
// New: a reference to a value slot.
public sealed class NeoReference<T> : NeoReference, IEquatable<NeoReference<T>>
{
    public string TargetId { get; }
    public T Value { get; set; }     // reads or writes the target slot; the set throws when the target is asset-owned or readonly
    public bool TrySet(T value);     // false when the target is asset-owned or readonly
}

// New on every generated class value: Reference(value.Field) in C#.
public NeoReference<T> ReferenceTo<T>(NeoField<T> field);

// Generated: `public Reference<int> Tracked;` and its collections.
public NeoReference<int> Tracked { get; set; }
public NeoList<NeoReference<int>> Waypoints { get; }
public NeoLookupSet<NeoReference<int>> Picks { get; }

// Generated: a collection reference is the collection's read-only view.
public NeoReadOnlyDictionary<int>? ScoresRef { get; set; }
```

- Assigning a `NeoReference<T>` property rebinds it. Setting its `Value` writes the target and leaves the reference alone.
- Two references are equal when they name the same row, so reference lists, sets and dictionaries compare entries by target.
- `NeoReadOnlyList<T>`, `NeoReadOnlyDictionary<T>`, `NeoReadOnlyDictionary<TKey, TValue>`, and the read-only set views gain `TryWritable`, so a collection reference can write its target when the target's store allows it.
- A reference's `OnChanged` listeners fire when it rebinds and when its target's value changes.
- Breaking: `Reference<Item?>` no longer compiles. Write `Reference<Item>?` for a reference that may be unset.

## [0.71.9] - 2026-10-15

- Fixed: writing into a saved instance could fail with a missing immutable default, such as `DefaultData`, when constructor replay reused an unchanged dependency. Reused defaults now retain their child and placement indexes throughout write validation. Existing exports and saves need no changes.

## [0.71.8] - 2026-10-15

- Fixed: authored initializers can construct immutable-only classes when their declarations replay, including animation tracks nested in a placed item variant. Ordinary runtime construction still rejects immutable-only classes, including after the same constructor site has run in an initializer.

## [0.71.7] - 2026-10-15

- Fixed: loading sparse instances could fail with an unbound generic-slot error when a required child contained a generic collection. Replay now defers temporary child wrappers until their stored fields are available. Existing exports and saves load without changes.

## [0.71.6] - 2026-10-14

- Fixed: a null `NeoReadOnlyColor`, `NeoReadOnlyVector2`, `NeoReadOnlyVector2Int`, `NeoReadOnlyVector3`, or `NeoReadOnlyVector3Int` threw a `NullReferenceException` when read into its nullable native type. It now reads as null, as a native value would. This covers `TextColor = active ? null : palette.Grey.Light;`, where C# types the conditional as the wrapper, and an unset optional member such as `Vector2? offset = collider.Offset;`. Both used to need a cast to the native type.

```csharp
// New on each read-only wrapper, beside the existing native conversion.
public static implicit operator Color(NeoReadOnlyColor value);    // unchanged; a null wrapper still throws
public static implicit operator Color?(NeoReadOnlyColor? value);  // new; a null wrapper reads as null
```

## [0.71.5] - 2026-10-14

- Fixed: a string in a local collection that happens to equal a live value id read back as the row it names. After `ids.Add(placed.Id)` on a local `List<string>`, `ids[0]`, `foreach`, `Where`, and a local dictionary's values returned that row instead of the string. Literals and query results that hold strings, their local mutations, and string collections a C# caller passes in now hold values, so their strings stay strings.

## [0.71.4] - 2026-10-14

- Fixed: `ToVariant` reran the target variant's `initialize`. It now runs only the variant's `Apply`, `Overrides`, and `ChildOverrides` on the instance as it stands, and `initialize` runs only on `Variants.X.Initialize()`. An instance remembers two variants: `instanceVariantId`, the variant whose `Initialize()` built it, and `instanceAppliedVariantId`, the variant `ToVariant` last applied. The applied variant's `Overrides` and `ChildOverrides` layer over the construction, and its `Apply` writes stay as overrides. `ToVariant(Base)` removes the applied layer, so the construction's own values return. A `ToVariant` on an instance constructed in the same evaluation records nothing. Neither does a `ToVariant` on an object nested inside another instance's construction: the variant's layers apply to it in place, so values its constructor's call site set, such as `new Entry("call-site") { Name = "Sprite" }`, stay. It used to become an instance of its own and lose them. Existing saves load unchanged. Requires CLI 0.81.1.

```csharp
// MemberValue (JSON model). New: the applied layer, beside the construction.
public string? instanceVariantId { get; set; }                // built by Variants.X.Initialize()
public string? instanceAppliedVariantId { get; set; }         // last applied by ToVariant
public string? instanceAppliedVariantRowValueId { get; set; } // its lookup row, when collection-bound
public bool hasInstanceAppliedVariant { get; }                // assigned, even to null (Base)
```

## [0.71.3] - 2026-10-14

- Performance: a write to a placed object that leaves it where it is no longer revalidates its whole grid or drops the grid's layer indexes. A variant swap is the common case. Each swap used to drop every tile and object index in the grid and revalidate every placement in it, so a night of plant growth cost O(plants²). Only the written object is validated now, and the renderer hears it changed in place. In Neowyn, a night that grows 72 plants into new stages takes 337 ms instead of 1152 ms.
- Performance: a variant swap replays its sparse root once. It used to replay the root a second time even when the swap's declarative halves cleared no pin, so nothing the replay reads had changed. Night 1 of the same benchmark now takes 269 ms instead of 337 ms.
- Performance: a variant swap keeps the views of the nested rows it keeps. It used to dispose every `NeoMember` node and generated wrapper under the swapped root, so a renderer holding the old wrappers destroyed and respawned the object's GameObject on every swap. The kept views read the new variant. Content a co-editor applies to a live save still rebuilds them all. In the same benchmark, night 1 now takes 182 ms instead of 269 ms, night 4 takes 194 ms instead of 383 ms, and planting a seed takes 6.8 ms instead of 8.1 ms.
- Performance: a variant swap builds `NeoMember` nodes only for the fields it reads. To address the swapped row, it used to build a node for every field of the object and every nested object, several times per swap. A node that gains a change listener still builds its whole subtree, so the listener hears every change below it. In the same benchmark, night 3 now takes 156 ms instead of 184 ms, and night 1 takes 175 ms instead of 182 ms.
- Performance: less repeated lookup work on every write and every evaluated expression.
  - A write plan no longer searches its own rows a second time after finding none.
  - A field's `OnChanged` handler, and the renderer's placement and pivot watchers, look up the one key they watch. They used to scan every child of the object for each change.
  - Each source-bearing expression saves and restores its trace position without a GC write barrier.
  - Grid queries skip empty object layers.
  - Virtual paths encode plain keys without the JSON writer.

  In the same benchmark, the three nights that grow plants take 546 ms together instead of 581 ms, and a night that grows none takes 57 ms instead of 61 ms.

## [0.71.2] - 2026-10-14

- Fixed: a save could fail to load with "Replay lost child ... at '$/Data/...'". Despawning an object loaded from a save removed the fields of a value that a constructor still names. Neowyn's pickaxe builds `new InventoryItemStack(item, 1, plant.Data)` and then despawns the plant. The plant's `Data` survived, but its fields were deleted, so the stack could not replay on the next load. Anything a constructor argument owns now survives its owner's removal with the argument.

## [0.71.1] - 2026-10-14

- Fixed: reapplying the variant an instance was built from with `Variants.X.Initialize()` reset any `Overrides` value on a nested class to that class's declaration default. The instance had never been expanded, so clearing the override's stored value replayed the nested row on its own instead of through the variant. Switching to a different variant was unaffected. In Neowyn, a seed placed in-session got a `SortingGroup.SortPoint` of (0.5, 0) instead of its variant's, so it drew over the player's feet until the save was reloaded.

## [0.71.0] - 2026-10-13

`NeoSpriteObject` extends `NeoObject` (P111). A sprite can be placed on an object layer, can have `Children` and `PlacementTiles`, and gets the spawn hooks. Requires CLI 0.81.0; run `neo pull` and `neo export` after upgrading.

```csharp
// Generated: a sprite is an object.
public partial class NeoSpriteObject : NeoObject, IReadOnlyNeoSpriteObject, INeoSpriteObjectValue

// Hooks now fire on every object in a placed hierarchy, not only the placed root.
public partial class AttackItemSprite
{
    protected override void OnObjectSpawned(NeoObjectBehaviour behaviour) { /* ... */ }
}

// New: true only on the placed root's behaviour.
public bool IsRoot { get; }
```

- Every object in a placed hierarchy gets its own `NeoObjectBehaviour` on its GameObject. `OnObjectSpawned` runs parents first, and `OnObjectDespawned` runs children first. Every behaviour in one hierarchy shares the root's `InstanceId` and `Cell`, and `GetComponentInParent<NeoObjectBehaviour>()` finds the nearest object.
- Breaking: code that finds placed objects with `GetComponentsInChildren<NeoObjectBehaviour>()` now also finds their children. Skip the ones where `IsRoot` is false.
- A sprite with no children and no sorting group still draws on its own GameObject. A sprite with either renders as an object node, with its art on a child GameObject, so the art's cell-span scale never reaches its children.
- Only a placed object's `Position` goes through the placement API. A composition child's `Position` is an ordinary write, so animating a nested sprite no longer probes the grid indexes.
- An object with `PlacementTiles = []` occupies no cells. It blocks no placement, and `GetObjects`, `GetTile` and `GetTiles` never return it. It still has a `Cell`.

## [0.70.0] - 2026-10-13

Function generics (P110). A function, native or interface function can declare its own type parameters, each with an optional constraint and default. Requires CLI 0.80.0; run `neo export` after upgrading.

```csharp
// Generated: a constrained generic method, plus a non-generic overload that binds the default.
public virtual IReadOnlyList<T> GetTiles<T>(IReadOnlyNeoCellPattern pattern, Vector2Int? offset = null) where T : class, IReadOnlyNeoTile;
public IReadOnlyList<IReadOnlyNeoTile> GetTiles(IReadOnlyNeoCellPattern pattern, Vector2Int? offset = null)
    => GetTiles<IReadOnlyNeoTile>(pattern, offset);

// Each cell's top tile is kept or skipped; nothing under it is a candidate.
IReadOnlyList<IReadOnlyDirtDryTile> dry = sprinkler.GetTiles<IReadOnlyDirtDryTile>(sprinkler.Item.Pattern);

// A generic native's handler receives the type argument as a C# type argument.
public T? Pick<T>(IReadOnlyList<IReadOnlyAnimal> animals) where T : class, IReadOnlyAnimal;

// The NeoScript type a C# type argument binds.
TypeInfo dog = client.TypeArguments.Of<IReadOnlyDog>();

// A generated call's table, one entry per tuple element, cached per tuple type.
TypeInfo[] table = client.TypeArguments.Table<(IReadOnlyDog, IReadOnlyCat)>();
```

- `GetObjects<T>`, `GetTile<T>` and `GetTiles<T>` filter in the query. `GetObjects<T>` no longer copies its result through a hidden `Where`.
- Breaking: `GetObjects`, `GetTile` and `GetTiles` without a type argument are no longer virtual. A hand-written C# override must override the generic method instead. Neowyn and HelloWorld have none.
- A generated generic call allocates no type-argument array, and the runtime binds each distinct set of type arguments once per function, however a call site alternates them.
- A handler for a generic native implements a generic method. `NeoTypeArgumentException` names a C# type with no NeoScript equivalent, or the row that failed a type argument.
- Fixed: a save could hold an instance that no load could replay, failing with "P75 could not replay sparse instance ... Constructor argument references missing value". It happened when an instance was built from a row its owner then removed, such as `new InventoryItemStack(target.Item, 1, target.Data)` followed by despawning `target`. The removal took the row the recipe still named. Despawns, field replacements, and the garbage collector now keep a row that a live recipe in any store names, until no recipe names it. In Neowyn, breaking a placed tulip with the pickaxe and picking it up corrupted the save. Saves already written with a dangling argument stay broken; this fix only stops new ones.

## [0.69.0] - 2026-10-12

`NeoCellPattern` is an ordinary generated class (P109). Its factories run their NeoScript bodies, its presets are stored values, the grid queries take an optional offset, and `NeoObject.GetTiles` reads every occupied cell's tile. Requires CLI 0.79.0; run `neo export` after upgrading.

```csharp
// Generated: factories and presets need a running client.
IReadOnlyNeoCellPattern reach = NeoCellPattern.Cross(1);
IReadOnlyNeoCellPattern here = NeoCellPattern.Center;
var custom = new NeoCellPattern(new[] { new Vector2Int(2, 0), Vector2Int.zero });

// Queries shift the pattern without building a translated one.
placed.GetObjects(pattern, offset); // the cells of placed.GetObjects(pattern.Translate(offset))

// New: the tile at each occupied cell, in pattern order.
IReadOnlyList<IReadOnlyNeoTile> GetTiles(IReadOnlyNeoCellPattern pattern, Vector2Int? offset = null);
var below = spawn.GetTiles(NeoCellPattern.Box(1), new Vector2Int(0, -8));

// The SDK grid APIs take any stored pattern.
public static NeoGeneratedClassValue? GetTile(this IReadOnlyNeoTileLayerRuntime layer, Vector2Int origin, INeoCellPattern pattern);
```

- Breaking: the SDK's `NeoCellPattern` and `NeoCellPatternExcluding` types are gone. The generated `NeoCellPattern` replaces them. It extends `NeoGeneratedCellPatternValue`, which implements `INeoCellPattern : IReadOnlyList<Vector2Int>` over the stored offsets and enumerates them without allocating. Factories and presets need a running client, so a `static readonly` field initialized from one throws. Read it after the client starts, as the HelloWorld sample's `LandingSceneGameplay` does.
- The SDK tile, object, and layer-link pattern queries take `INeoCellPattern`.
- `GetObjects` and `GetTile` take an optional `offset`. Null or omitted is zero, so IR compiled with one argument returns what it did.
- `NeoObject.GetTiles(pattern, offset)` returns the tile at each occupied cell of the pattern, in pattern order, and skips empty cells. Each cell uses the grid layer precedence, as `GetTile` does.
- Fixed: the generated C# `GetTile` threw "NSProperty getter returned an asset-owned class value where a saved value was expected" for any authored tile. It now returns the placed tile however it is stored.
- `Contains`, `Cells`, `WithCenter`, `WithoutCenter`, `Translate`, and `Union` stay native. They return an ordinary `NeoCellPattern` temporary, and a no-op such as `Translate(Vector2Int.zero)` returns its receiver.
- Fixed: a nested construction inside a sparse instance threw "Constructor argument references missing value" when a value it read changed, if one of its class or collection arguments was built by its owner and not kept as one of its fields, such as `new Shape(new Config())`. The owner now replays it.

## [0.68.0] - 2026-10-11

Set members (P108). A `Set<T>` member keeps insertion order and holds no two equal entries. Requires CLI 0.78.0; run `neo export` after upgrading.

```csharp
// Generated for `public Set<int> Lucky;` and `public Set<Hero> Allies;`
public virtual NeoSet<int> Lucky { get; }
public virtual NeoSet<Hero> Allies { get; }

save.Lucky.Add(3);           // true
save.Lucky.Add(3);           // false: nothing is written and OnChanged does not fire
save.Allies.Add(ann);        // Class entries compare by identity
save.Allies.UnionWith(party);
```

- `NeoSet<T>` implements `ISet<T>`, and `NeoReadOnlySet<T>` extends `NeoReadOnlyList<T>`. Value entries compare by their stored value: floats by their float32 bits, so `-0` equals `0`, and decimals ignore trailing zeros. Vector, color, sprite, and audio entries come back as read-only wrappers such as `NeoReadOnlyVector2`. A generic `Set<T>` bound to one of those kinds hands out the writable type `T`, and writing a field of an entry throws: remove the entry and add the new value. `ExceptWith` and `IntersectWith` remove every entry in one write.
- A multi-select Enum now generates `NeoEnumSet<E>` (read-only: `NeoReadOnlyEnumSet<E>`) instead of `IReadOnlyList<E>`, and stores option ids. It has no setter: replace `save.Elements = options` with `save.Elements.Clear(); save.Elements.UnionWith(options);`.
- A `Set<T>` property on an interface or abstract getter returns `INeoReadOnlySet<T>`, which owned Sets, multi-select Enums, and multi-select references all implement. An owned Set of Class entries can satisfy an interface `Set<T>` but not an abstract class getter: C# collection interfaces are invariant, and codegen reports the mismatch.
- NeoScript: `Add` of an entry the Set already holds does nothing, and `Remove` and `Contains` match by the same key. `ToSet()` keeps the first occurrence of each entry in order. A `Set<T>` parameter follows the container it holds, an owned Set or a multi-select reference.
- Fixed: the read-only interface of a field closed over a member-bound class argument, such as `Bag<Vector2> Pocket`, named `IReadOnlyBag<NeoReadOnlyVector2>`. That doesn't compile against the class it reads, `Bag<NeoVector2>`. It now names `IReadOnlyBag<NeoVector2>`. Run `neo export` with the matching CLI release.
- Fixed: NeoScript `Add` on a `List<T>` or `Set<T>` whose `T` is bound to a Class threw "Unsupported write target type 'Generic'". The value is now imported, as it is for a `List<Hero>`.

## [0.67.4] - 2026-10-11

- Fixed: a save written before 0.66.1 broke reads of `readonly` constants on stored instances. The stored row still keyed each instance's own copy of the constant, which replay no longer creates, so the C# accessor threw "has no value" and NeoScript read the raw id. A key that resolves nowhere now reads the shared declaration value. In Neowyn, the held tool's `BaseFlipX` broke on old saves, so the tool flipped inconsistently and switched hands facing up.

## [0.67.3] - 2026-10-11

- Fixed: a `readonly` member set at a nested call site, such as `new BodyArmSprite(config) { Behavior = .Arm }` inside a list default, lost that value whenever an input of its constructor changed. The leaf replayed on its own and only restored call-site fields its constructor had also written, and since 0.66.1 a constructor no longer stores a constant. The member then read the shared declaration value. In Neowyn, equipping a tool reset the tool layer to `.Centered`, so it mirrored to the wrong hand facing up.
- Fixed: a runtime-constructed instance that left a required `readonly` constant unset threw "left required member unset" instead of reading the shared value.

## [0.67.2] - 2026-10-11

- Changed: "has no matching type descriptor" now names the generic parameter and its kind, such as `'T' (Int)`, instead of the parameter's id.

## [0.67.1] - 2026-10-11

- Fixed: a generic class without a declared constructor failed to construct from NeoScript with "Cannot construct open generic class", as in `new Box<int>()`. Its type arguments now close it.
- Fixed: a generic class constructing with its own parameter, such as `public Bag<T> B = new Bag<T>();` or `return new Bag<T>();`, now closes `T` through the instance. That includes an initializer with fields, such as `new Bag<T> { N = 3 }`. Run `neo export` with the matching CLI release.
- Fixed: a subclass that forwards its parameter, such as `class SubBag<U> : Bag<U>` constructed as `SubBag<int>`, left the base's `T` unbound.
- Fixed: calling a generic method on an instance constructed in NeoScript, such as `new Holder<string>().Make()`, threw "Generic NSFunction type … is unbound for this receiver."
- Fixed: a stored closure called through another instance, such as `holder.MakeField()` from a static, ran with the caller's `this` instead of the instance that owns it, as the web runtime does.

## [0.67.0] - 2026-10-11

Unbound references (P107). A `Reference<T>` member with no `@settings(collection:)` selects any stored row of `T` or a subclass. Requires CLI 0.77.0; run `neo export` after upgrading.

```csharp
// Generated for `public Reference<Hero>? FavoriteHero;`
public virtual IReadOnlyHero? FavoriteHero { get; set; }

if (save.FavoriteHero?.TryWritable(out Hero hero) == true)
{
    hero.Health = 8;
}
```

- Each selected row resolves through its own member and store. A Save, Session, or User row resolves writable, and an asset row read-only, so the generated property returns the read-only interface. A multi-select reference returns `NeoLookupSet<IReadOnlyT>`.
- `Add` on an unbound reference accepts any stored row of its declared class or a subclass. A generic `T` checks its constraint.
- A NeoScript write through an unbound reference to an asset row throws, as any runtime-owned write to an asset does.
- `LookupMember.collectionMemberId` is nullable.

## [0.66.1] - 2026-10-09

- Fixed: loading a save rebuilt every constant Immutable member once per stored instance. Each now reads the one shared declaration value. In Neowyn, where each of 638 grass tiles rebuilt its `SmartTile`, loading a save drops from ~5.1 s to ~1.1 s, its 0.65.0 time.
- Fixed: an Immutable constant whose value holds a writable member, such as a Save field, was shared by every instance. Each instance now evaluates its own.
- Changed: a `readonly` member whose declared value is a literal holding nothing writable is shared like an Immutable constant, as it was in 0.65.0. Instances that don't set it store nothing. Readonly collections stay per instance, since a constructor can still change their membership.
- Changed: writing a shared constant value throws.
- Fixed: a constant Immutable member declared `null` re-evaluated its declaration on every read.

## [0.66.0] - 2026-10-08

`readonly` is init-only, as in C#, on Save, Session, Immutable, and User classes. Requires export schema 42 and CLI 0.76.0; run `neo export` after upgrading.

```neo
class MixerGroup(string name) {
  public readonly string Name = name;
  public readonly List<MixerChannel> Children = [];
  public float Volume = 1;
}
```

- A readonly member is set by its initializer, a constructor, an object initializer block, or an authored value, then never written. Each instance stores its own value, so `readonly Name = name` works.
- A readonly collection's entries are fixed after construction. Generated `Add`, `Remove`, and `Clear` throw; each entry keeps its own mutability.
- Runtime construction no longer sets Immutable members. Generated C# factories drop their parameters, and an initializer block, constructor body, or base clause that sets one throws. The value is never stored with the instance.
- An Immutable member whose declaration reads neither `this` nor a constructor argument is a constant: every instance reads one shared value. Any other Immutable member is evaluated per instance, with its own `this` and constructor arguments, and re-evaluates after a reload.
- `Clone()` shares an authored or constant Immutable value and re-evaluates a per-instance one.
- Fixed: an Immutable child of a runtime-constructed instance read null, or was left behind in Session after the instance joined a Save list.

## [0.65.0] - 2026-10-08

NeoScript clears a listener set with `OnChanged.Clear()`, on a stored member or an instance getter. Requires export schema 41 and CLI 0.75.0; run `neo export` after upgrading.

```neo
public void Dispose() {
  this.Value.OnChanged.Clear();
}
```

- On a stored member, `Clear()` removes every handler from Save and Session wiring, including `@listeners` defaults. An authored default stays suppressed by an empty set, as removing it with `-=` does.
- On a getter, `Clear()` ends the subscription. A constructor can't clear one.
- Fixed: a getter subscription whose handlers' receivers were all removed stayed in memory until the observed row went away, and the memo kept that getter's reads the whole time. The next change to the getter now ends it.

## [0.64.0] - 2026-10-08

P106: NeoScript subscribes to an instance getter with `OnChanged`, as generated C# already does. Requires export schema 40 and CLI 0.74.0; run `neo export` after upgrading.

```neo
public void Listen() {
  this._quantity.Value.OnChanged += this.OnQuantityChanged;
}
```

- Subscribing reads the getter once. When something that read depended on changes, the SDK reads the getter again and calls each handler with the result, after the outermost NeoScript execution or `RunTransaction` ends. Several changes before then call it once, and an equal result still calls it.
- A getter subscription lives in the client's memory for the play session. It never reaches the save, the export, or `root.Session` rows. Replacing or removing the receiver ends it.
- A C# watch no longer goes deaf after a getter read throws or returns a value the memo can't cache. The memo keeps what the read depended on, for C# watches and NeoScript subscriptions alike.
- Fixed: a NeoScript `OnChanged` handler on a stored member couldn't read `root`. It threw "Cannot read property 'Save' of null".

## [0.63.0] - 2026-10-08

P105: the game presents dialogues in one place, and the SDK queues them. Requires export schema 39 and CLI 0.73.0; run `neo pull`, then `neo export`, after upgrading. A project generated before this release doesn't compile against it.

```csharp
// Before: every caller started and presented its own dialogue.
if (MyGameNeo.Instance.Dialogues.Talk.TryTrigger(npc, out NeoDialogue dialogue))
{
    dialogue.OnShow += ShowLine;
    dialogue.OnFinish += () => npc.Save.Talked = true;
    dialogue.Start();
}

// After: subscribe a presenter once. Callers pass an optional onFinish.
MyGameNeo.Instance.Dialogues.OnTrigger += dialogue => dialogue.OnShow += ShowLine;
MyGameNeo.Instance.Dialogues.Talk.TryTrigger(npc, () => npc.Save.Talked = true);
```

- `OnTrigger` fires when a dialogue takes its turn. Subscribe the dialogue's `OnShow`, `OnPause`, `OnFinish`, and `OnError` there; the SDK calls `Start()` right after the handlers return. One dialogue runs per client.
- `TryTrigger(dialogueId, onFinish)`, the generated group `TryTrigger(onFinish)` and `TryTrigger(value, onFinish)`, and `NeoDialogueReference.TryTrigger(onFinish)` replace the `out NeoDialogue` and `out NeoDialogueTriggerResult` overloads. They return true when the dialogue started or queued. A request made while a dialogue runs waits its turn, in request order. A request for a dialogue that's already running or queued returns false. With no `OnTrigger` subscriber, every request returns false and logs one warning. `NeoDialogueTriggerResult` is gone; failures are logged.
- The `NeoDialogue` constructor and `NeoDialogue.Start()` are internal. Only the queue creates and starts a dialogue.
- A group's `OnEligibleError` no longer hears `TryTrigger` failures. The logger gets them instead.
- `onFinish` runs when the turn ends: after the dialogue finishes, fails, or is disposed, and before the next queued dialogue starts. Disposing the client drops the queue without running any `onFinish`.
- A queued dialogue records its visit when it starts, not when it's requested. It starts as it was selected, without re-checking its conditions.
- Add `NeoDialogueReference.CanTrigger()`. `CanTrigger` never queues anything.
- NeoScript requests dialogues through `root.Dialogues`, which mirrors the generated `Dialogues`: `TryTrigger`, `CanTrigger`, `VisitCount`, `HasVisited`, and one entry per dialogue group. `NeoDialogueReference` values get `TryTrigger(onFinish)` and `CanTrigger()`. A NeoScript `onFinish` runs as its own outermost call. A request made while effects drain or getter changes are held starts after they finish.

## [0.62.1] - 2026-10-07

- Every project has a User root, so `Project.rootUserMemberId` and `NeoClient.user` are no longer nullable. A project without `rootUserMemberId` fails to load with "Project field 'rootUserMemberId' is required." The SDK no longer has any code path for a project without a User root.

## [0.62.0] - 2026-10-07

P104: a project's `root.User` data lives in one user file per player and release channel, apart from saves. Requires export schema 38 and CLI 0.72.0; run `neo pull`, then `neo export`, after upgrading. A schema 37 export fails to load with the upgrade message.

```csharp
// The first store to start loading owns the user file. Loading it loads User data.
var store = new NeoProjectStore();
await store.LoadAsync();
float volume = MyGameUserNeo.Instance.User.Settings.Volume;
MyGameUserNeo.Instance.User.Settings.Volume = 0.5f;
await MyGameUserNeo.Instance.CommitAsync();

// Before any store loads, wait for one instead.
var user = await MyGameUserNeo.WhenLoadedAsync(cancellationToken);
```

- Codegen emits `MyGameUserNeo : NeoUserClient` beside `MyGameNeo`. `Instance` throws "The user file hasn't loaded. Load a `NeoProjectStore`, or await `MyGameUserNeo.WhenLoadedAsync()`." until the current store loads. `NeoUserClient` has `Client`, `CommitAsync`, and `RunTransaction`.
- Save clients read User data from the user client, without copying it. User effects and lifecycle hooks run only in the user client. Save clients' `root.User` writes throw "Only User code can change User data. C# changes it through the generated user client." The user client's writes reach every loaded save as external changes. Save data can't hold a delegate or reference to User data.
- `NeoProjectStore.Current` is the first store to start `LoadAsync`, and `NeoProjectStore.User` is its user file's `NeoSaveSynchronizer` (`Kind` is `NeoSaveFileKind.User`). Attach its `OnConflict` and `OnMigrationRequired` before `LoadAsync`. Editor and tooling stores pass the new `loadUserFile: false` constructor parameter; their saves read authored User defaults, and `NeoClient.ReadsUserFile` is false for them. `NeoLoader.Load` throws "Load a `NeoProjectStore` before loading a save. User data needs its user file." with no current store, and "This save's store isn't `NeoProjectStore.Current`, so it has no user file." for a save from another store. A custom `INeoSaveLoader`'s `Schema` must be `NeoProjectStore.Current.Schema`. A store that loaded its user file can't load again: dispose it and load a new store.
- `LoadAsync` builds the user client, so for a project with a User root it completes a frame later, like `MyGameNeo.Load`. Await it; don't block on it with `GetAwaiter().GetResult()`.
- The user file never blocks a load. Offline, the local copy loads. Without an `OnConflict` handler, the newer head wins. A file the server deleted, or another account's, loads defaults. Unreadable content moves to `user.unreadable` before defaults load. Signing in applies the account's file to the running user client. The user file can't be archived or cloned.
- Custom `INeoLocalSaveStore` implementations must add `LoadUserAsync(string key)` and `CommitUserAsync(string key, string content)`. `NeoFileLocalSaveStore` writes `user.json` and `user.unreadable.json` beside the saves, and `ListSaveIdsAsync` lists neither. Custom `INeoApiClient` implementations must add `GetUserFileAsync(string releaseChannelId)`. A create that finds the channel's user file throws `NeoUserFileExistsException`, whose `Existing` file the synchronizer adopts.

## [0.61.0] - 2026-10-06

- Add eager collection queries including Any, All, SelectMany, stable OrderBy, Last, Single, Skip/Take, Reverse, and Concat.
- Support `is not` with pattern bindings and flow narrowing.
- Add Debug.Log, LogWarning, LogError, and Assert with authored NeoScript locations and injectable diagnostic sinks.
- `NSGetterResult.error`, trigger warnings, and setter error logs now append NeoScript frames in a distinct `NeoScript Name (uri:line:column)` format. Hosts that parse these strings should handle the added lines. Host exception stacks remain unchanged.
- Add `NeoScriptDebug.FormatError`, `NeoScriptDebug.FormatFrames`, and `NeoClient.ScriptDebugSink` for host formatting and diagnostic routing.
- Export schema 37 requires Neo Compose SDK 0.61.0; inline runtime data uses schema 36. Existing valid compiler-revision-17 bodies remain supported.

## [0.60.0] - 2026-10-06

P103: generated Neo enums are real C# enums, so game code can `switch` on them. Run `neo export` after upgrading so generated code matches; a project generated before this release does not compile against it.

```csharp
// Before
if (planetOptionId == Planet.jupiter.optionId)
    return art.JupiterSprite;

// After
return planet switch
{
    Planet.jupiter => art.JupiterSprite,
    Planet.saturn => art.SaturnSprite,
    _ => null,
};
```

- Each enum emits `[NeoEnum(typeof(PlanetOptions))] public enum Planet` and a static `PlanetOptions` class: `FromOptionId(string)`, `OptionId(this Planet)`, `ToOptionIds(IEnumerable<Planet>?)`, `IsKnown(string)`, `TextId(this Planet)`, and `Text(this Planet, NeoClient? client = null)`. Each member's number is a hash of its option id, so reordering, adding, or deleting options never remaps a Unity `[SerializeField]` enum field. Saves and NeoScript keep option ids.
- Migrate `value.optionId` to `value.OptionId()`, `value.Text` to `value.Text()`, `Planet.FromOptionId(id)` to `PlanetOptions.FromOptionId(id)`, `Planet.IsKnown(id)` to `PlanetOptions.IsKnown(id)`, and `Planet.TextForOptionId(id)` to `PlanetOptions.FromOptionId(id).Text()`. The implicit `string` conversions are gone. Optional enum values are `Planet?` value types.
- An option id the enum doesn't declare, such as an option deleted with "keep orphaned", becomes a negative value through the new `NeoUndeclaredEnumOptions<TEnum>`. It round-trips its id and lands in a `switch`'s `default` arm.
- Enum parameter defaults are constants: `Pick(Direction mode = Direction.North)` replaces `Pick(Direction? mode = null)`, so passing `null` no longer means the default.
- `NeoPlayDirection`, `NeoSelectorRefreshKind`, and `NeoSpriteMaskInteraction` are C# enums with `NeoPlayDirectionOptions`, `NeoSelectorRefreshKindOptions`, and `NeoSpriteMaskInteractionOptions`. `NeoAnimationClip.PlayLoop`, `PlayOnce`, `PlayOnceAsync`, `PlayFixedLoop`, and `PlayFixedLoopAsync` take `NeoPlayDirection direction = NeoPlayDirection.Forward` instead of `NeoPlayDirection? direction = null`, so an explicit `null` no longer compiles. `NeoSpriteMaskInteractions.ToUnity` takes the enum; convert `INeoSpriteObjectValue.MaskInteraction` with `NeoSpriteMaskInteractionOptions.FromOptionId` first.
- `NeoDictionary<TKey, TValue>` and `NeoReadOnlyDictionary<TKey, TValue>` constrain `TKey` to `struct, System.Enum`. `INeoEnumOption` is removed.

## [0.59.0] - 2026-10-06

P101: `neo export` exports local edits before they're pushed. Requires CLI 0.70.0 for local exports.

- `ProjectExportMetadata.localExport` is true when `project.json` includes edits that aren't pushed.
- A player build of a local export fails with "project.json is a local export with edits that aren't pushed. Run `neo push`, or revert the edits and run `neo export`, then build again."
- `NeoProjectStore.LoadAsync` on a local export keeps saves in `persistentDataPath/NeoCompose/LocalExport`, even when a `localStore` is passed, and never reaches the server. It drops the API client and authentication, disposes the realtime provider, and `Authentication` and `RealtimeProvider` return null from then on. It warns once, naming what it ignored. A save made in local mode stays in that folder, so cloud sync never uploads it later.
- The Project card in the Neo Compose window shows "Local export" while the stamp is there. Its tooltip names the workspace the export came from and how to leave local mode.

## [0.58.1] - 2026-10-06

- The Neo Compose window fits Unity's default 320 px window width again. In 0.58.0 it needed 502 px and showed a horizontal scrollbar that hid the Account and Project buttons: the account and project names each reserved 205 px, and the Project row gained an "Edit in web" button. The names now clip when space runs short, and the window needs about 300 px.
- The window's subtitle reads "Links this Unity project to a Neo Compose project." without the `neo export` sentence.

## [0.58.0] - 2026-10-05

P100: the `neo` CLI exports Unity projects, and Unity ingests what it wrote. Every Unity project must run `neo pull`, then `neo export` (or `neo export --unity-project <dir>`), after upgrading. Requires export schema 36 and CLI 0.69.0. A schema 35 export fails to load with "Project export schema version 35 is unsupported … Run `neo pull` and `neo export`."

- Export schema 36 splits value rows out of `project.json`. Main's rows live in `Partitions/main.json`, and each named partition in its own file under `Partitions/`. `project.json` lists them in a `partitions` index. A client reads `project.json` and the main partition when it loads, and reads a named partition's file the first time `LoadValuePartition` asks for it. That file is parsed and validated once per loaded project, however many clients share it.
- `IProjectDataSource` reads partition files, and `NeoJsonProjectDataSource` takes them with `project.json`. `FromFile` reads both from disk, for editor tools:

  ```csharp
  // Before
  public interface IProjectDataSource
  {
      Awaitable<string> ReadProjectJsonAsync();
  }
  new NeoJsonProjectDataSource(File.ReadAllText(projectJsonPath));

  // After
  public interface IProjectDataSource
  {
      Awaitable<string> ReadProjectJsonAsync();
      string ReadPartitionJson(string file); // relative to project.json; main thread only
  }
  new NeoJsonProjectDataSource(projectJson, partitionJsonByFile);
  NeoJsonProjectDataSource.FromFile(projectJsonPath);
  ```

- A Lookup default whose target sits in a named partition no longer fails construction. It is checked when that partition loads, and the client throws when the last partition loads without it.
- Unity ingests `neo export` instead of downloading. The CLI writes generated code, `project.json`, partition and localization files, and `Library/NeoCompose/export.json`. Unity then applies that file's config, imports what changed, copies project files from the workspace, and runs post-synchronize. An open editor ingests within about a second, with or without the Neo Compose window open. Headless, `NeoComposeBatchSync.Run` ingests and exits `1` when there is no export. A rig overlay is applied to ingest and never saved to the committed config asset. An export for another project or version stops with an error naming the ids that differ.
- The Neo Compose window selects the project and release channel, shows the version, and edits the Unity export settings. It no longer synchronizes, downloads, or holds a realtime subscription. It never changes `versionId`: `neo branch switch` does, and `neo pull` and `neo export` bring the data in.
- Removed with the download path: `NeoComposeSynchronizer`, `NeoComposeSyncResult`, the editor export cache, hot reload, `NeoComposeEditorRealtime`, the editor sync preferences, `NeoComposeGeneratedFiles`, and `NeoComposeBatchSync.RunWithoutExit`, `SynchronizeAsync` and `ResolveConfig`. `INeoComposeEditorApiClient` keeps its project, release channel, version and export-settings calls, and loses the export, delta, snapshot and file-download calls with their response models. `INeoComposeHttpClient.DownloadAsync` and `NeoComposeWebRequests.DownloadBytesAsync` are gone. `INeoComposeConfirmationService` keeps only `Confirm`.

  ```csharp
  // Before
  NeoComposeBatchSync.Run();             // signed in, downloaded, synchronized
  await NeoComposeBatchSync.SynchronizeAsync();

  // After: `neo pull`, `neo export --unity-project <project>`, then
  NeoComposeBatchSync.Run();             // ingests Library/NeoCompose/export.json
  ```

- Messages that told you to synchronize or re-export now say "Run `neo pull` and `neo export`."

## [0.57.5] - 2026-10-05

- NeoScript and the generated C# setter can assign a Class value to a Save-allowed field of an Asset record when the field defaults to `null`, such as `this.History = new QuestHistory();` on a quest in `Assets.Quests`. Before, NeoScript threw "Cannot bind missing member 'History' on an immutable parent" and the C# setter threw "the stamped leaf has no authored value to shadow". The value now lands in the Save store at the field's stable id, as a scalar Save write does, and the Asset record is not cloned. Generated getters and NeoScript reads such as `this.History != null` see it, method calls on it write to Save, and it survives a save and reload. Fields that do not allow Save storage still reject the write.
- Save writes under an Asset record stay reachable after a later write re-expands the record. Before, the garbage collector could treat those Save rows as unlinked once they were materialized.

## [0.57.4] - 2026-10-05

- An empty header base clause can build a base with declared constructors from its member initializers and the base block when none of those constructors accepts zero arguments. Required base constructors still need their arguments, and declared `: base()` calls still require a callable base constructor. Matches CLI 0.68.4 and fixes neo-compose #1186.

## [0.57.3] - 2026-10-05

- A stored row that leaves out a field with a computed default now loads with the initializer's value. Before, the client failed to load with "has a computed default and cannot be materialized as a literal". This covered authored lookup and collection entries, Save and Session rows, and rows stamped with a variant. An unset optional class field whose class has computed fields now reads null instead of failing the load.
- When a row's omitted defaults cannot be evaluated, the client logs an error that names the row and its class, then keeps loading or finishes the write. This happens when an initializer reads a missing value, or reads a constructor argument that a row without a constructor doesn't have. Those fields read as unavailable. Rows created by a constructor or variant still fail to load when their replay fails.

## [0.57.2] - 2026-10-05

- A variant change replays the target variant's `initialize`. If a field initializer in that closure clones a value, the closure can now write to the clone. An example is a plant built with `Data = item.DefaultData.Clone()` that then sets `placed.Data.DaysGrown = 1`. Since 0.57.0, `ToVariant` threw "Cannot mutate value '…' because it is not session-owned", so Neowyn could not sleep a night with plants planted. A write that replays such an instance, for example replacing its `Data`, threw the same error and is fixed too. Clones and imports made during a replay now stay temporary to that replay, as they did before 0.57.0.

## [0.57.1] - 2026-10-05

- A descendant accepts an ancestor's field token, as in `currency.OnChanged(ValueWatcher<int>.Fields.Value, handler)` on a `MinIntWatcher`. `NeoChangedArgs.Has` and `TryGet` match the token's member by name, and regenerated classes pass the per-field `OnChanged` and `GetLocalizedTextId` up to the class that declares the member. Before, the per-field call threw "Field 'Value' is not defined on this generated type.", and an aggregate handler never saw the change. Use the matching CLI 0.68.1 and regenerate.

## [0.57.0] - 2026-10-04

- Run `OnChanged` subscriptions on logical class members after committed gameplay writes, including virtual defaults, packed values, collections, and remote Save updates. Session listeners remain temporary.
- Persist listener edits separately from value overrides, with per-owner conflict checks and Save format capability negotiation. Copies preserve authored and durable wiring while remapping internal receivers.
- Export schema 35 is required. Compiler revision 17 remains supported. Use the matching app and CLI 0.68.0.
- Import listener-bearing Save JSON through `NeoClient` attached to its loaded `NeoSaveSynchronizer`, then call `CommitAsync(forceCapture: true)` to validate owning paths.
- An unordered `List` default can hold a constructed Class entry that needs evaluation, such as `new QuestItemDelivery(...)` reading an index. Before, replaying the class that declares it threw "Unordered List default for '…' initializer returned unowned value", so no save loaded. The entry now joins the list like its static siblings and is found by the list's indexes ([#254](https://github.com/ryanbliss/neo-compose-dotnet/issues/254)).
- A closed subclass can override a virtual NSFunction typed by its base's generic parameter, such as `MinIntWatcher : ValueWatcher<int>` overriding `T Apply(T next)` with `int Apply(int next)`. Before, `NeoClient` failed to construct with "compiled argument 0 type does not match its declared signature". Validation now reads the inherited signature through the overriding class's bindings, including their nullability. A generic subclass that forwards the parameter still validates against it unbound ([#255](https://github.com/ryanbliss/neo-compose-dotnet/issues/255)).

## [0.56.2] - 2026-10-04

- NeoScript can assign a Class value to a Session or Save leaf of a static record, such as `this.Child.Shape = new ShapeBox { Width = 7 };`. Before, it threw "Cannot rebind 'Shape' on an immutable parent". It now does what the generated C# setter does: the value takes the leaf's own id in the leaf's store, and the record is not cloned. A local, a returned object or a C# view that held the value then reads and writes the leaf, in later executions too. The record must still author the leaf, even as `null` ([#243](https://github.com/ryanbliss/neo-compose-dotnet/issues/243)).
- Generated smart tile assets load again. `NeoRuleTile` moved to its own `NeoRuleTile.cs`, so Unity finds its script. Before, each saved tile asset had no script, loaded as null, and every sync deleted and recreated it. The next sync replaces each broken asset once, so its GUID changes; after that, syncs reuse it. The sync also deletes any asset in `Assets/Neo/Generated/Tiles` or `RuleTiles` that no tile class maps to, such as those left by tile classes deleted on 0.56.1 or earlier ([#241](https://github.com/ryanbliss/neo-compose-dotnet/issues/241)).

## [0.56.1] - 2026-10-04

- A stored `List` or `Dictionary`, or a `Where` over one, reaches C# as its entries' values. Before, C# got the entries' row ids when NeoScript passed one to a native function or returned one from a getter, function or `NeoDelegate`. A list of audio clips threw "Required AudioClip argument could not be resolved", and a list of strings read as ids.
- A getter that returns a stored collection notifies its watchers when an entry changes, not only when the collection does.

## [0.56.0] - 2026-10-04

- NeoScript `float` is a C# `float`. Generated members, constructor parameters, function parameters and returns, generic bindings, and lifecycle hooks such as `Update(float deltaTime)` use `float` where they used `double`. `INeoSmartTileRule.MinAnimationSpeed` and `MaxAnimationSpeed` are `float`. Requires CLI 0.67.0; regenerate after upgrading.
- Float arithmetic rounds to 32 bits after every step, matching the web evaluator, as do `Math.Sqrt` and `ToFloat`. `int` division truncates toward zero, so `7 / 2` is `3`. Before, it returned `3.5`. Compiler revision 17; re-export from a deployment at revision 17.
- A native function with a `List` or `Dictionary` parameter receives the collection. Before, generated code cast NeoScript's list straight to `IReadOnlyList<T>` and threw `InvalidCastException`.
- A native function declared to return `float` hands NeoScript a `double` widened from that float, so its result compares equal to the same NeoScript value.

## [0.55.0] - 2026-10-03

- P98 lifecycle hooks. A class that implements a `@system(kind: .ScriptRuntime)` interface gets that hook called on each instance. Requires schema 34 and CLI 0.66.0. `OnLoad` runs when an instance becomes live and `OnUnload` when it stops, including at client disposal. A rendered object gets Unity's `Awake`, `OnEnable`, `Start`, `FixedUpdate`, `Update`, `LateUpdate`, `OnDisable`, `OnDestroy`, `OnApplicationPause` and `OnApplicationQuit`, plus the 2D trigger and collision messages. Unity hooks run in play mode only.
- `NeoClient.StartEffects` is now `StartScriptRuntime`. Generated clients call it, so regenerate with CLI 0.66.0.
- Hooks run in the effect drain: unloads, then loads, then Unity events, then effects. A hook counts toward `EffectRunsPerDrain` per instance, so hooks that keep undoing each other stop with a `NeoEffectCycleException`. A failing hook logs a `NeoLifecycleHookException` and the drain goes on. `Start`, the per-frame hooks and the application hooks run outside the drain, each as its own execution, and never count.
- An instance that leaves the data still reads its last rows in `OnUnload`, `OnDisable` and `OnDestroy`, and so does any hook in that drain that reads it. A hook that writes those rows fails with an `InvalidOperationException`. A class change replaces the instance: the old class's `OnUnload` runs, then the new class's `OnLoad`.
- `Update` and `LateUpdate` get Unity's `deltaTime` in seconds, and `FixedUpdate` gets `fixedDeltaTime`. A physics message names the other Neo object through `other`, or null when it is not one. `OnCollisionEnter2D` and `OnCollisionStay2D` also get the contact normal and the relative velocity in cells per second. Renderers add a relay component only to GameObjects whose class has the message's hook, and index colliders only while some class has a physics hook.
- A renderer registers a spawned object's root before lifecycle hooks run, so a hook's write during spawn reaches it.

## [0.54.2] - 2026-10-03

- NeoScript can assign a field of a local vector, color, or sprite that no Neo value row backs, such as `Vector2Int progress = new(0, 0); progress.x++;`. Before, it threw "Assignment receiver is not backed by a Neo value row". The local rebinds to a copy, so another local copied from it keeps its value.

## [0.54.1] - 2026-10-03

- A Class segment frame from a static segment, such as `new NeoAnimationSegmentFrame<NeoCollider?>(value: null)`, no longer throws "already owned by parent value" when it plays. The leaf gets a copy of the frame's value, and a `null` frame clears it. Before, any clip with such a frame failed to start.

## [0.54.0] - 2026-10-03

- `Collider` is on `NeoObjectBase`, so sprite children and object layer links render a `BoxCollider2D` too. Requires CLI 0.65.0. Tile layer links flatten into their parent's tilemap and have no collider host.
- Collider changes update the existing `BoxCollider2D` in place. A null collider disables it. Before, any collider change rebuilt the object's GameObject.
- Segment tracks may target a Class member, such as `NeoObjectBase.Collider`. Each frame writes the whole value; a `null` frame clears it. A frame held over several clip frames is written once.
- Assigning a Class value to a Session or Save leaf of a static record now stores the value at the leaf's own id. Before, it threw "Cannot rebind". The record must author the leaf, even as `null`. Assigning `null` clears the leaf in its own store instead of throwing "Cannot write immutable asset data". NeoScript assignments still throw ([#243](https://github.com/ryanbliss/neo-compose-dotnet/issues/243)).

## [0.53.0] - 2026-10-02

- A placed object's transform sits at its pivot. With a sorting group, the `SortingGroup` is on the object itself, at the authored sort point, and a `Content` child cancels that offset, so the art does not move. An authored collider keeps its place on the art. Before, the object sat at its placement corner, with a `Sorting Group` child at the sort point. A Rigidbody2D, NavMeshAgent or anything else added to the object now moves its feet.
- The renderer writes a placed object's moved transform back to `Position` in `LateUpdate`. A Rigidbody2D, a NavMeshAgent or game code can move the object directly. That write does not move the object again. Any other `Position` write, from a script, an animation or a remote client, still moves it. Read-only objects are not written.
- An object keeps the fractional part of its `Position` and is measured from its link's origin. Before, it sat at the cell it rounds to, and a later `Position` write ignored the origin.

## [0.52.0] - 2026-10-02

- Class, interface, List, Set and Dictionary values compare by identity when the compiler marks the comparison (`reference`) in `==`, `!=`, `Contains`, `IndexOf` and `Remove`. They are equal when they are the same value id or the same detached instance; a different row with identical fields is no longer equal. Requires compiler revision 16 (CLI 0.64.0).
- In Neowyn, with 288 plants, re-evaluating `Evaluation` took 97.2 µs instead of 103.1 µs per plant with every memo entry forgotten, 82.8 instead of 87.0 µs after watering, and 114.2 instead of 120.0 µs after a change to each plant's own row. These are means of two alternating 8-round passes each, on the same SDK build, with and without the flags.

## [0.51.3] - 2026-10-02

- A forgotten getter keeps its grid readers listed, as it already kept its row readers. Evaluating it again over the same cells revives it without indexing them again; a change to a row it read still drops them.
- A capture keeps its grid reads in an array and compares them in place, without copying each read's references out of a list.
- A collection callback whose body only tests its entry's type with `is` no longer rents a scope.
- Assigning a bool, string or number to a detached object's member checks scalar members first.
- In Neowyn, with 288 plants, re-evaluating `Evaluation` took the same time as on 0.51.2, within the noise of a loaded machine. Over four alternating 8-round passes the per-plant mean was 102.3 µs against 102.8 µs with every memo entry forgotten, 87.9 against 87.5 µs after watering, and 116.6 against 116.0 µs after a change to each plant's own row.

## [0.51.2] - 2026-10-02

- Recomputing a getter after something it read changed costs less. In Neowyn, with 288 plants and 20 rounds each, re-evaluating `Evaluation` took:

  | Plant evaluate (µs per plant) | 0.51.1 | 0.51.2 |
  |---|---|---|
  | Every plant's memo entry forgotten | 189.6 | 101.2 |
  | After watering (grid reads only) | 153.1 | 86.3 |
  | After a change to each plant's own row | 189.8 | 115.4 |

  `CurrentStage` dropped from 13.6 to 6.6 µs and `CanHarvest` from 18.9 to 7.1 µs.
- The memo lists, for each row, cell, placement and grid, the entries that read it. A change takes a row's whole list out of the index. A forgotten entry keeps its row reads, and evaluating the getter again over the same rows revives it, so only its grid reads are indexed again. Dead readers are swept once they outnumber live ones.
- A capture records a row once per capture: row references and value nodes remember the capture that last read them. A capture removes repeated reads once, comparing ids by reference, before an enclosing capture inherits them. A memo hit replays an entry's reads into a capture at most once.
- Effects stay listed under the reads of their last run when a change queues them, and a run over the same rows revives the entry it replaces. In the HelloWorld fixture, net of the write that causes it, an effect run costs 2.9–3.1 µs and 160 bytes against 3.55 µs and 162 bytes on 0.51.1.
- A getter evaluated while no dependency capture listens no longer records value ids. Its entry misses once under a capture, which evaluates the getter again and keeps the ids.

## [0.51.1] - 2026-10-02

- An authored row that only defines a value is no longer an effect instance: a variant's graph, an authored row only constructor arguments name (such as a variant's `Overrides` template), and every row either owns, including the virtual rows a variant's root replays. Authored rows now find liveness through their owned parents as Save and Session rows do, so a listed or bound row that a constructor argument also names stays live, as does an authored row nothing owns, such as a partition's. Loading or unloading a partition row that has constructor arguments rechecks every instance. Neowyn's sparse plant stage templates had run `@effect CheckCues` at load, and every run threw.

## [0.51.0] - 2026-10-02

- P97 `@effect` functions. A NeoScript function marked `@effect` runs once for every live instance of its class, then again whenever something its last run read changes. That can be a row in any store, a grid cell or placement it queried, or a memoized getter's reads. The function member's new `Effect` field (`NeoEffectKind.None` or `Auto`, schema 33) carries the marker. An override inherits it when absent and may turn it on or off for its class and below.
- Authored rows are live. A Save or Session row is live while an authored row, its store's root, or a static binding holds it through its owned parents. An instance starts when the commit or load that makes it live drains, and stops when a commit removes or replaces it, a store or partition unloads, or the client is disposed. A variant swap replaces the instance.
- Effects drain at the outermost write boundary: a NeoScript execution, a commit, a leaf write, or `RunTransaction`. They drain before getter watchers hear the settled state, and their writes join the same change batch. An effect's own writes never run it again. Effects that write what each other read stop after `NeoClient.EffectRunsPerDrain` (100) runs of one effect in a drain, logging a `NeoEffectCycleException`. A run that throws logs a `NeoEffectException` naming its class, member, and instance, and keeps the reads it made before throwing. Native function handlers run outside the capture, so their reads are never dependencies.
- `NeoClient.StartEffects()` starts them and is idempotent. Generated project clients call it once their native function invokers and views are registered. The server codegen revision changed with it, so the next synchronization regenerates existing projects; code generated before then runs no effects. A project with no `@effect` function pays a field check per write and indexes nothing.
- Rebinding a static member reruns the effects that read it. A loaded or unloaded value partition now forgets the getters that read its grid, its rows, or their containers.
- Measured in the explicit HelloWorld fixtures, net of the write that causes it, an effect run costs 3.1–3.3 µs and 160 bytes against 2.2 µs and 259 bytes for a direct call to the same body: 1.38–1.47×. A change one instance read runs only that instance's effect: 3.8–4.0 µs per write at 100 and 1,000 instances. A change every instance read costs 2.8 µs per run at 100 instances and 3.2 µs at 1,000, at 160 bytes each. A run that reads the same rows as its last run leaves the dependency index untouched.

## [0.50.1] - 2026-10-02

- Synchronization refreshes generated code after server codegen changes, including projects with no record edits. The generated-file manifest stores the server revision and sends it with incremental requests. Missing or changed revisions force one full export while unchanged C# contents still use hash negotiation. SDK package versions do not invalidate the export.
- `ExportProjectDeltaAsync` accepts an optional `codegenRevision` argument; full and incremental export responses expose the server revision.

## [0.50.0] - 2026-10-02

- `NeoClient.RunTransaction(Action)` holds the `OnChanged` handlers a block of C# writes reaches until the block returns, as a NeoScript execution already does: each changed field raises once, after every write. Writes still commit as they happen, so reads inside see them. Nothing rolls back when the block throws, and the held handlers still run. Transactions nest, and NeoScript executions inside join the outermost. Watering 288 plants in Neowyn with its loop wrapped took 185–209 ms instead of 328–355 ms, with a 194–219 ms worst frame instead of 339–366 ms; it allocates up to 0.8 MB more for the held changes.
- Generated project clients (`MyGameNeo`) extend the new `NeoProjectClient`, which holds the client, its roots, and the forwarding members the generated class used to emit. An API added to `NeoProjectClient` reaches every project with a package update, without regenerating: `MyGameNeo.Instance.RunTransaction(...)` is the first. Synchronize after updating to adopt the new base. Code generated by an earlier version still compiles against this one, but until it is regenerated, the tile grid authoring preview can't find the generated project.
- The post-synchronize processor and the tile grid authoring preview find the generated project by its `NeoProjectClient` base instead of reflecting over its `Client` property and `ResolveDialogueValue` method.

## [0.49.0] - 2026-10-02

- Class-valued computed getters now keep the object they construct. Repeated C# and NeoScript reads share that mutable instance until a row or grid dependency changes. A watcher's re-read rebuilds it once for later readers. Existing Session row results are also memoized.
- Constructed getter results remain computed values with no storage setting. Detached results stay in memory until a caller needs Session rows or a value ID. Assigning a result or its owned child into a stored member takes an independent copy. Construction and clone output rows are excluded from the producer's dependencies, while getters reading the shared output still observe mutations.
- In the explicit getter fan-out fixture, repeated construction fell from 1.35–1.41 µs and 200 bytes per read to 0.21–0.22 µs and no per-read allocation at 100 and 1,000 receivers. Generated C# accessors are unchanged.

## [0.48.3] - 2026-10-02

- Full Unity exports send hashes of the local generated C# files and download only changed contents when the server supports hash negotiation. Missing files and local edits are repaired; renames preserve Unity GUIDs. `INeoComposeEditorApiClient.ExportProjectAsync` now accepts an optional `generatedFileHashes` argument, and `NeoComposeGeneratedFile.content` can be null when its `contentHash` matches the request.
- Timestamp-only updates and literal sprite slice changes that retain the same file stay on the incremental export path. Script and structural edits still rebuild the export when they may change media inclusion. Adding a reference to a file outside the current export now correctly rebuilds the file manifest.
- Generated Tile and RuleTile assets retain a stable name and are saved only when their serialized contents change. Effective sprite and rule changes are still detected even when the tile class timestamp is unchanged. The tile database is saved only when its entries change.

## [0.48.2] - 2026-10-02

- A getter read from C# that returns an object its body constructed no longer writes that object to the store. To decide whether the memo could keep the result, the read looked up the result's row, and a temporary has a row only once it is attached, so every read attached the whole object. A function returning the same object never did. In Neowyn, this alone took a read of a plant's `Evaluation` getter from 461 µs and 346 allocations to 154–155 µs and 8.2.
- Reading a getter again while a still-current, value-less memo entry already holds its reads records nothing new. Nothing it read has changed, so the result again can't be kept, and an enclosing capture still records the reads as they happen. A repeat read of `Evaluation`, which Neowyn's plant controller watches, went from 154–155 µs to 79–82 µs. The same body as a function measures 78 µs.
- A memo entry keeps each read once. A capture records reads in lists as they happen, and the entry it becomes drops the repeats, comparing ids by reference: a row's reads share the id string it stores. Memo keys hash once. Indexing, forgetting, and every replay into an enclosing capture now walk only distinct reads; an `Evaluation` capture holds about 115 of its 480–540.
- A getter whose last result was a temporary records no value ids of its own, since its entry keeps only reads. An enclosing capture still records them.
- Together, with the first fix as the baseline: the read an `OnChanged` handler makes after a change went from 254–256 µs to 129–143 µs, against 78 µs for the function, which tracks nothing. A cold read, with every memo entry forgotten, went from 286–295 µs to 160–170 µs, against 108 µs for the function. Memoizable getters recompute faster too: `CurrentStage` from 18.2 to 13.1–14.6 µs, `CanHarvest` from 26.7 to 19.3–20.8 µs.
- A night of growth at 288 plants, 0.48.1 → 0.48.2: 51.3–51.5 MB allocated with a 540–553 ms worst frame → 22.4 MB and 253–278 ms. The same night with `Evaluate()` as a function allocates 19.9 MB, with a 227–249 ms worst frame. Watering every plant: 20.2 MB → 10.2 MB.

## [0.48.1] - 2026-10-02

- A variant apply no longer walks the whole save to decide which rows it released. It proves them unreachable from their own incoming links, as other writes already did, and its commit reuses the apply's last replay of the root instead of replaying it again. Planting in Neowyn, measured in its EditMode harness over 12 batches of 12 plants, 0.48.0 → 0.48.1: a batch took 377–692 ms and allocated 64–117 MB, growing with the garden; it now takes 79–128 ms and 18–19 MB at every garden size.
- A night of growth in Neowyn, 144 plants, converts ~170 tiles and swaps 144 variants. Each tile conversion now resolves only the grid link it converts under, not every link on the grid. Setting a different rule tile no longer refreshes its 3×3 neighborhood a second time after Unity's own rule tile refresh, and sprite lookups find their asset database entry by file id instead of scanning every synced file. A night went from 113–123 ms to 103–107 ms in the same harness.
- Relinking a list row and rebuilding a list's children test id instances before calling into string comparison, and a collection's first change in an execution copies its ids exactly once.
- A class node binds its function and getter children when they are first read, or when it is enumerated, instead of when it is built. Most nodes never read them: a placed plant's tree held 37 such children out of 74. A variant apply builds a fresh tree for its receiver every time, so every night's growth paid for them on all 144 plants.
- A NeoScript assignment of a sprite or audio clip to a member whose parent the store already holds is a leaf write, as other scalar assignments are, and assigning the value the store already holds writes nothing. A variant's `apply` that sets the same sprite each night no longer commits a write plan for it.
- A direct tile conversion finds its grid through containment edges only, as the placement validator does. A row that references the grid no longer adds it to the walk.
- Those three cut a night of growth further, measured in the same harness over four runs each: it allocates 10.5–10.8 MB instead of 12.9–13.2 MB and takes 98 ms instead of 109 ms (median). A batch of 12 plants allocates 17.4–18.2 MB instead of 18.7–19.3 MB.

## [0.48.0] - 2026-10-01

- A computed property's `OnChanged` fires when anything its getter read changes: a row, a grid cell, or a placement. It used to fire only for a getter that queried a grid, and then for every instance of the class, because instances share the property's node. It now fires for the one instance whose getter read the change, once per read: the handler reads the new value, which arms it again. `OnChanged(Fields.X, handler)` and `OnChanged(handler)` read each computed field once when they subscribe, so they hear the first change. A getter whose result can't be memoized, like one returning a Session row, or whose read failed, is heard the same way.
- The getter memo is the getters' only dependency tracking. Dropping a memoized getter because something it read changed is what notifies its watchers. A grid change now drops only the getters that read a cell or placement it names, instead of every getter that queried any grid on any write to a world row.
- A leaf write, a placed object's move, a partition load or unload and a schema reset notify getter watchers once every index they touch is current. A getter read while a write is still moving a grid's indexes skips the memo and reads the grid as it stands.
- A NeoScript execution notifies getter watchers once, when its outermost execution exits. A getter that three of its writes reach is heard and read once, with the final value, not three times with the values in between. A commit already notified them once. An execution that mutated a stored collection delivers them with its other changes.
- `NeoTileGridRenderer` redraws a nested sprite or part when one of its computed `Sprite`, flip, mask, `SortingOrder` or `Enabled` members changes. A getter's change is raised on its own value, where a write bubbles to the placement, so the nested value's binding passes it on.
- A getter that queried a grid, read again through the same property node or row reference while a NeoScript execution held pending writes, could answer from before those writes. It now commits what the grid query would see first, as a read through the memo already did.
- Breaking: `NeoScriptGridReads` is removed, and `NeoMemberNSFunction.Invoke` and `InvokeAsync` no longer take a `gridReads` parameter.

## [0.47.1] - 2026-10-01

- Assigning a Class value another parent owns to a member in another store, like `this.HeldColor = item.Color` from a Save script with `item` an asset, copies it with fresh ids. It used to write a Save or Session row at the source's id, which every unscoped reader of the source then saw instead: writing through the new member changed the source too, and assigning `null` to the member cleared it. A save written that way could fail to load with "has a computed default and cannot be materialized as a literal". A value nothing else owns still keeps its ids.

## [0.47.0] - 2026-10-01

- NeoScript mutations of a stored list, lookup set or dictionary no longer cost time proportional to the collection on every call, so N mutations in one execution are linear, not quadratic. Every `Add`, `Insert`, `RemoveAt`, `Remove`, `Clear` and `dict[key] = value` used to commit on its own, copying the whole row each time. One execution's mutations now stage into one batch: a list grows in a buffer and takes its exact row once, and the entries the mutations released are released once. Measured in the HelloWorld EditMode harness, 0.46.0 → 0.47.0, median ns per mutation:

  | Mutation, N in one execution | N = 100 | N = 400 | N = 1,600 |
  |---|---|---|---|
  | `Save.Names.Add(x)` | 31,800 → 8,900 | 59,900 → 8,200 | 171,300 → 7,900 |
  | `Save.Names.Insert(0, x)` | 57,700 → 8,800 | 150,800 → 8,200 | 501,700 → 8,200 |
  | `Save.Names.RemoveAt(0)` | 45,900 → 2,900 | 132,500 → 2,600 | 438,900 → 2,700 |
  | `Save.Dict.Add(k, x)` | 43,000 → 7,900 | 110,700 → 7,300 | 394,500 → 7,100 |
  | `Save.Dict[k] = x` | 43,800 → 7,900 | 110,000 → 7,200 | 389,200 → 7,100 |
  | `Save.Items.Add(new Item())` | 61,100 → 20,800 | 116,800 → 19,800 | 315,700 → 19,900 |
  | `Session.Items.Add(new Item())` | 33,700 → 7,500 | 69,800 → 6,800 | 221,900 → 7,700 |

  The batch stays pending across the reads and writes a loop interleaves with its mutations: `Count`, index and key reads, a `Contains` that finds its entry, index and key writes, compound assignments like `dict[k] += v`, reads and writes through a pending entry, like `Items[0].Name` or `Groups[k].Add(x)`, moving entries between collections, and the continuation or `catch` after an `await`. A native call or a C# view read commits what came before it, and a grid query does so only when a layer index reads a pending collection. Scripts read exactly what they wrote. Median ns per loop iteration, N = 100 → N = 1,600: `Names.Add(x); c = Names.Count` 10,700 → 8,800; `Names.Add(x); Names[i] = y` 12,400 → 11,300; `Dict[k] = x; Dict[k] += x` 18,000 → 15,800; `Names.Add(x); Save.Gold = i` 10,500 → 9,700. A read the batch can't affect, like `Save.Part.Name` while `Save.Names` is pending, costs what it costs with no batch. The commits that write a collection, validate it and reclaim an execution's temporaries no longer scan it once per entry either.
- Once a NeoScript execution has mutated a stored collection, C# `OnChanged` handlers for its writes wait until the outermost execution exits, and then run in the order their changes were first raised, not in program order. From then on, a handler never runs inside a C# write the execution called. A handler that reacts to one member by reading another no longer sees a collection without the execution's earlier mutations. Each changed collection raises one notification per execution, not one per mutation.
- Adding an entry of a Session collection to a Save collection copies it with fresh ids, whether or not anything else still reaches it. It used to keep its ids when it stayed reachable.
- Assigning a collection to a list index or dictionary key, like `Groups[k] = ["x"]`, stores its entries as rows, as assigning it to a class member does. It used to store each value as if it were an entry's id.
- A local list's `Add` grows the list in place instead of copying it: 1,000 `Add`s to a local list went from ~1,640–1,890 to ~157–175 ns each.
- A `Select` lambda returning a number of its declared type skips coercion: ~71 → ~49 ns per element. Loops read numeric literals unboxed, and collection snapshots read each entry's row through a node they keep.

## [0.46.0] - 2026-10-01

- The SDK's own overhead is cut across NeoScript evaluation, calls between C# and NeoScript, and generated C#, so what remains in a game's frame is mostly the work its scripts ask for. Measured in the HelloWorld EditMode harness, 0.45.0 → 0.46.0, median of five rounds:

  | Path | 0.45.0 | 0.46.0 |
  |---|---|---|
  | `while` loop, per iteration | 388 ns, 1,958 allocations per evaluation | 105 ns, 3 |
  | `for` loop, per iteration | 319 ns, 955 allocations per evaluation | 103 ns, 1 |
  | `foreach`, per iteration | 199 ns | 65 ns |
  | List index read, per iteration | 508 ns, 1,004 allocations per evaluation | 148 ns, 3 |
  | Dictionary index read, per iteration | 668 ns, 1,014 allocations per evaluation | 242 ns, 13 |
  | Dictionary `foreach`, per iteration | 410 ns, 314 allocations per evaluation | 92 ns, 15 |
  | String concatenation, per element | 655 ns, 5 allocations | 149 ns, 1 |
  | `Count` / `Where` / `Select` lambda, per element | 125 / 140 / 161 ns | 60 / 82 / 88 ns |
  | Condition / `Math.Clamp` | 75 / 152 ns | 23 / 33 ns |
  | C# → static NSFunction | 0.43 µs | 0.11 µs |
  | C# → instance NSFunction | 0.77 µs | 0.14 µs |
  | NeoScript → native Function | 1.76 µs, 12 allocations | 0.17 µs, 0 |
  | NeoScript closure call | 0.49 µs, 3 allocations | 0.10 µs, 0 |
  | NeoDelegate member-target call | 0.54 µs, 1 allocation | 0.14 µs, 0 |
  | C# `NSAction` invoke, 2 listeners / none | 1.43 µs, 8 allocations / 0.44 µs, 6 | 0.16 µs, 0 / 0.002 µs, 0 |
  | NeoScript action call whose listener writes | 4.47 µs, 11 allocations | 1.15 µs, 2 |
  | Static getter / NSProperty compute | 0.72 µs, 2 allocations / 0.88 µs, 5 | 0.11 µs, 0 / 0.14 µs, 0 |
  | Declared construction | 1.41 µs, 4.1 allocations | 0.92 µs, 2.1 |
  | C# NSProperty setter / NeoScript assignment | 6.69 µs, 37 allocations / 5.01 µs, 33 | 1.04 µs, 2 / 1.01 µs, 3 |
  | Generated property read / function call | 0.42 / 1.23 µs | 0.07 / 0.36 µs |
  | Generated `int` member write | 1.68 µs | 0.59 µs |
  | Generated list / lookup set / dictionary `foreach` | 0.35 µs, 2 allocations / 1.45 µs, 6 / 0.36 µs, 2 | 0.16 / 0.51 / 0.23 µs, 0 |
  | Generated list `Add` of a NeoScript temporary, 50 entries | 99 µs, 492 allocations | 19 µs, 33 |
  | Generated list `RemoveAt`, 50 entries | 118 µs, 542 allocations | 26 µs, 10 |
  | Generated list `Add`, growing to 1,000 entries | 836 µs, 3,385 allocations | 39 µs, 33 |
  | Generated list `RemoveAt`, shrinking from 1,000 entries | 1,043 µs, 4,868 allocations | 64 µs, 10 |

  A list write's allocations no longer grow with the list: the write plan indexes only the links it changes, a list rebuilds only the children a write changed, and commit walks, staging and parent indexes are pooled. Instructions dispatch on an internal code, loops keep their locals unboxed, call sites bind their callee, its arguments and its native invoker once, and frames, scopes and contexts are pooled. Generated collections enumerate without allocating, and nodes subscribe to value changes without a delegate per subscriber. An NSFunction checks its returned value's Class identity where C# calls into NeoScript, not on every NeoScript-to-NeoScript call.
- Removing one instance of a class no longer disposes the node of a value-less member (a Function or computed property) that every instance shares. Removing a list entry used to break that member for its siblings. Holders are now counted, and the node is disposed when the last one releases it.
- **Breaking:** NeoScript evaluation and generated-type calls must run on one thread at a time. The pooled argument buffers, scopes, contexts and staging are no longer guarded against concurrent calls, which used to fall back to fresh allocations.
- **Breaking:** a `NeoClient.NeoNativeFunctionInvoker`'s `args` array is valid only until the invoker returns. A NeoScript call site reuses the array for its next call, so copy any argument you keep. Generated bindings read their arguments immediately and are unaffected.
- **Breaking:** the schema member kinds (`NullMember` through `DecimalMember`) are sealed. `Instruction` and `ActionListenerInstruction` can no longer be subclassed directly outside the SDK, and every concrete instruction except `WhileInstruction` (the base of `DoWhileInstruction`) is sealed. They are deserialized shapes, as the IR classes sealed in 0.44.0 are.
- **Breaking (binary):** `GetEnumerator()` on `NeoReadOnlyList<T>`, `NeoReadOnlyDictionary<T>`, `NeoReadOnlyDictionary<TKey, TValue>`, `NeoReadOnlyLookupSet<T>` and `NeoReadOnlyDialogueReferenceSet` returns a public struct `Enumerator`, so `foreach` allocates nothing. Source that uses `foreach`, LINQ or the interfaces compiles unchanged. Recompile code that calls these methods directly.
- `NeoMember.HandleChildChanged` is `protected internal virtual`. `NeoMemberClass.inheritanceChain` and `mergedSchema` are empty arrays, not empty lists, until the class resolves.

## [0.45.0] - 2026-09-30

- Evaluating NeoScript costs less CPU and allocates almost nothing beyond the objects a script builds. A NeoScript temporary keeps a few members in the object itself instead of a separate slot array. An enum literal evaluates to one shared array instead of a copy per evaluation; nothing writes an enum value in place. Repeat member reads reuse the record's child slots and the Class of a row reference. Getter call sites cache their receiver's schema entry, and pooled function frames keep their bound parameters. Immediate calls skip resume bookkeeping, small switches scan their labels, and lists the evaluator allocated skip alias lookups. A call site resolves its native Function's declaration once, including a cell pattern argument's call, and a grid query keeps its receiver's placement until a grid change moves it. In Neowyn's per-plant `Evaluate`, the cost fell from 144 µs to 102–103 µs per plant at 72 plants and from 150 µs to 106–107 µs at 288 (with the profiler markers compiled out, below). Allocations fell from 84 to 8 per plant: the 6 objects the script builds, the C# view and its `Scores` array.
- Generated C# allocates less. A static member's binding and node, a lookup set and a detached list view are cached on first read. A static class getter falls from 1,406 ns and 3 allocations to 541 ns and none; a lookup-set getter falls from 338 ns and 2 allocations to 265 ns and none. Generated calls pass up to four arguments without an array (`InvokeFunction`, `InvokeStatic`), and setters for `int` and `bool` members share their write payloads. Writing an `int` member no longer boxes the number. An `int` write fell from about 7 allocations to 3.
- **Behavior change:** the SDK's profiler markers compile only when the project defines `NEO_COMPOSE_PROFILING`. That covers the `NeoScript.<Function>` marker every NeoScript Function call opened, and the `NeoCompose.Write.*`, `NeoCompose.Replay.*`, `NeoCompose.Evaluation.RefreshRow`, `NeoCompose.Values.Reachability` and `NeoCompose.Animation.ResolveSegment` markers. Without the define they are not compiled at all, so they cost nothing in the editor or development builds. Add `NEO_COMPOSE_PROFILING` to Scripting Define Symbols to see them in the Profiler or read them with a `ProfilerRecorder`.
- New API for generated code: `NeoGeneratedTypesSupport.Value` overloads for `int`, `int?`, `bool` and `bool?`, `NeoGeneratedTypesSupport.ReadSelectedId`, `ReadEnumSingle` and `ReadEnumList`, `NeoMemberNSFunction.InvokeStatic` overloads for zero to four arguments, and the protected `NeoGeneratedClassValue.TryGetDetachedView`, `TryReadDetachedLookup`, `ComputeProperty` and `InvokeFunction` overloads. Code generated by a Neo Compose server with these changes requires this version.

## [0.44.0] - 2026-09-28

- **Breaking:** remove the NeoScript execution budget. `NeoScriptExecutionBudgetLimits` and `NeoScriptResourceLimitError` are gone, and `NSGetterEvaluator.Context` no longer takes an `executionBudgetLimits` argument. Loops, collection operators, `List.Repeat`, string building and constructors run to completion. The budget capped a whole top-level call, so Neowyn's `World.ProcessSleep` failed at 144 plants with "NeoScript produced collection entry limit of 10000 exceeded" because its grid queries added up across every plant. The bookkeeping cost allocations on every call as well. The web evaluator still has the budget, so the shared parity case "nested loops share the top-level iteration budget" now runs to completion here.

- Re-applying the variant an object already has no longer replays the object. `ToVariant` still runs the variant's Apply and clears the members the variant answers, but when the variant and row are unchanged and no answered member was pinned, a replay would reproduce the current expansion, so it (and the Initialize it re-runs) is skipped. In Neowyn's nightly `RefreshVariant` at 72 plants, replay time fell from 134 ms to 2 ms.

- **Breaking:** commits run off the main thread. `CommitAsync` captures the save on the main thread, then serializes it on a worker and writes the local file and the cloud commit in parallel. The written content is never parsed back: the local save and the next commit's no-op baseline reuse the one snapshot. A commit started while another runs queues behind it. The new `NeoClient.IsCommitting` stays true while a commit runs or waits in the queue, or while a live session's auto-commit is scheduled, so a host can show a saving indicator. `NeoFileLocalSaveStore` writes on a background thread. Await `CommitAsync`: blocking on `GetAwaiter().GetResult()` no longer works, because the commit resumes on the main thread. A commit needs later frames to finish, so a save on quit or pause must keep the app running until `IsCommitting` is false (for example, by returning false from `Application.wantsToQuit` until then). A realtime revision from a co-editor now waits while an auto-commit is scheduled or a commit is in flight, and a commit started while a revision is being applied waits for that revision, so disk, staged content and memory stay in order. A write made while a revision is being applied is still replaced by it. A change whose best-effort cloud commit failed now reaches the cloud with the next commit, which diffs against the cloud head instead of the unsynced local save. Each commit's cloud patch carries exactly the writes it captured, so a write that lands while a commit is in flight goes out with the next one; an auto-commit that is already running no longer swallows it. An explicit live commit starts its flush alongside the local write and reports success once both settle. Commits also no longer walk the save for unlinked values; `FindUnlinkedSaveValueIds` and `RunGarbageCollector` remain available on demand. At 72 Neowyn plants the commit's main-thread cost fell from 212 ms to 0.39 ms for the call, and no frame during it exceeds 3.1 ms. Cloud sync moved its whole-save work off the main thread too. At that size (2,260 rows) each live flush spent about 15 ms copying the diff baseline and 6 ms serializing the local file. A classic cloud commit paid the same two costs. The flush now copies on a worker while the patch is on the network, the classic commit reads its baseline without copying it, and both serialize on a worker. A session's first fork, a co-editor revision and a keep-remote conflict resolution copy and serialize on a worker too.

- Writes that keep a row in the same unordered list no longer notify the list. The list's membership is unchanged, and the row's own notification already refreshes its entry. Every tile conversion used to rebuild its layer's whole list wrapper, so a night of conversions was quadratic in the layer size. Tile-grid reads also reuse the client's cached class schemas and each layer-link class's validated target layer instead of rebuilding them on every read. At 72 Neowyn plants, `ProcessSleep` fell from 377 ms to 203 ms (median of three nights, 201–264 ms).

- **Behavior change:** a changed object keeps its GameObject. The renderer used to despawn and respawn an object for any change to its own row, re-running `OnObjectSpawned` and dropping components and animation state that game code had added. It now updates the existing GameObject in place (placement cell, sort point, sprites, visibility) unless the change alters what the hierarchy is built from: its composition children, their names, sprite sizes, sorting groups or colliders. `NeoObjectBehaviour.Cell` now follows the instance's current cell.

- NeoScript temporaries no longer become rows. A NeoScript `new` (class or declared constructor) builds an in-memory object that keeps its members in slots, and it becomes rows only when something needs one: assigning it to a stored member, a field write through one of its vectors or colors, `this` escaping its constructor, or C# asking for its id. Row reads resolve a row's class and child rows once through cached class and value nodes instead of repeating id lookups. A temporary returned to C#, for example an `NSFunction` result, reads through its generated class without becoming rows. It attaches when C# needs a row: its `valueId`, a write or a subscription. A single-selection lookup field keeps its selected ids in its slot and reads as the selected object. In Neowyn's per-plant `Evaluate` at 72 plants, the cost fell from 1220.9 µs to 616.0 µs per plant (787.6 µs without the C# views). On the current Neowyn corpus, whose preference lines each hold a lookup, it is 697–954 µs per plant (three runs).

- The NeoScript interpreter allocates far less per call. Function parameters and locals bind by layout slot, synchronous calls run their frames in place, and call stacks reuse frames pushed from the same parent. Loop bodies, switch sections and try/catch blocks assign an enclosing binding where it was declared instead of copying every visible binding back after each pass. Loops pool their body scopes and keep their frames free of closures, and collection operators walk a struct cursor instead of callbacks. Switches dispatch through a label map cached on the instruction, and construction sites resolve once per schema. Grid queries resolve each layer's cell index once. Small-number and component boxes are shared, enum id arrays pass through normalization, and marshalling subjects are formatted only when a check fails. Call, member-read and placement sites cache their resolved target per receiver Class. Records remember their child rows' value nodes, and a row's unwrapped value is memoized on its node. Variable reads remember their slot per scope layout, and function frames live on one stack per evaluation context family. Project and partition JSON is read with short strings interned, and save JSON reuses those strings, so id comparisons succeed on reference equality. Normalization skips its rewrites for primitives, row references and enum ids. In Neowyn's per-plant `Evaluate` at 72 plants, the cost fell from 725 µs to 144 µs per plant (four interleaved runs), and allocations from 1,847 (137.7 KB) to 84 (5.3 KB) per plant. At 288 plants it is 150 µs per plant, and a pass no longer triggers a collection.

- **Breaking:** the NeoScript IR classes are sealed: every concrete `Pointer`, `Instruction`, `Function`, `Operation`, `TypeInfo` and `MemberValue` kind. They are deserialized shapes, not extension points, and sealed classes make the interpreter's type dispatch cheaper.

- New API for generated code: `NeoDetachedValue`, `NeoGeneratedTypesSupport.DetachedClassId`, a `detachedFactory` argument on `ReadNSPropertyClass` and `ReadRequiredNSPropertyClass`, the `NeoGeneratedClassValue(NeoClient, NeoDetachedValue, bool isReadOnly)` constructor, and the protected `TryReadDetached`, `DetachedList` and `DetachedReadOnlyList`. Code generated by a Neo Compose server with detached views requires this version.
- A generated class value constructed in C# (`new X()`) is now the value's identity. NeoScript calling a native function on it, for example through a `NeoAction` listener, reaches that wrapper's `FunctionHandler`. It used to resolve a second wrapper with no handler and throw `NeoFunctionHandlerMissingException`. Constructed, cloned and id-resolved values with no inferable member now share one registry key, and the wrapper made by the generated constructor claims it when the key is free. Dispose it when you are done, as with any registered wrapper.
- **Behavior change:** `OnChanged` hears NeoScript collection writes, and hears each changed member once per commit. A list or dictionary used to skip every change to its row that its own mutator had not made, so a NeoScript `Add`, `Clear` or keyed assignment notified neither the live collection nor its parents, on Save and Session values alike. Every writer now notifies. Listeners run after the commit that changed the value, once even when several of that member's rows changed. A list's changes from one commit merge into one `NeoListChangedArgs`. `SetSerializedValue` of a whole list or dictionary, `Unset`, assigning an unordered list and writing a list entry by index also notify once where they used to notify twice. In Neowyn, one Save inventory `AddStack` raises the generated `OnChanged` once, where it raised it 14 times before, and a C#-constructed `PendingSaleInventory` cart, which never heard its `AddStack`, now hears it once.

## [0.43.4] - 2026-09-27

- The incremental export cursor no longer sends `versionsStamp`. It is version metadata, not document position, and the server now ignores it (P94). Sync states saved by earlier versions still load; the stored stamp is dropped. Requires a Neo Compose server that accepts a cursor without the stamp.

## [0.43.3] - 2026-09-26

- Reuse static NeoScript function wrappers through `NeoMemberNSFunction.GetOrCreateStatic`, preserve cached contexts across ownership changes, and reuse eligible scalar getter contexts. Store getter memo records as structs.
- Keep numeric comparisons and nested math intrinsics unboxed; math uses pooled argument values and stack-allocated numeric scratch space while preserving evaluation and validation order.

- Reuse eligible direct synchronous interpreter contexts and cache local binding slots per resolved implementation. Numeric locals carry unboxed arithmetic values between instructions. Forked, native, constructing, closure-producing, failed, and suspended calls keep independent context lifetimes; schema/save/partition invalidation releases cached execution graphs.

- Reuse immutable list-entry change notifications across descendant edits and avoid boxed index-update enumerators. Nested callbacks restore the outer list event. Changed committed rows still receive independent snapshots.

- Reuse dependency-invalidated animation segment payloads across loops, skip unchanged scalar writes before allocating replacement rows, and reuse cleared rendering snapshots safely across nested updates. Clip FPS and dynamic frame-function evaluation are unchanged.

- Reduce interpreter overhead with value-type execution results and numeric intermediates, pooled internal call arguments with span-based binding, reusable successful getter/delegate scopes, and lazy delegate/grid subscription state. Native callbacks still receive owned argument arrays, suspended calls retain their scopes, and schema invalidation still resolves replacement implementations.

- Cache numeric boxes on their source rows and avoid per-notification dictionaries for single-field generated change events. Retained event arguments remain independent of later changes; numeric caches are excluded from serialization.

- Reduce interpreted function-call allocations by initializing fresh contexts in place and reusing bounded, cleared scopes after successful synchronous calls. Deferred and suspended scopes retain their own lifetimes. Schema-cache invalidation now also drops resolved function bodies and signatures so replacement implementations are picked up on the next invocation.

- Reduce allocations from repeated scalar writes, including animation updates: create reference-transfer callbacks and generic cycle tracking only when needed, and look up schema fields without boxing an enumerator. Write validation, notifications, and reference-transfer behavior are unchanged.

## [0.43.2] - 2026-09-25

- Fix a reloaded save losing a sparse row's default members after a few writes, which surfaced as NeoScript "Missing key '…' on object". A stored class row inside a sparse root, for example Neowyn's `Save.World.Time`, replays as its own root when it omits a defaulted member such as a Session `NeoAction`. A write that replayed the enclosing root took the row over as part of its own footprint. The next write under the row then treated it as the enclosing root's spine and dropped its virtual members, including the action's listeners. The row now stays its own root, as it is after a fresh load.

## [0.43.1] - 2026-09-24

- Fix `ToVariant` rejecting a sparse placed object with "Variant must preserve the occupied cells" when its footprint didn't change. Applying a variant replays the object twice before committing. The second replay mistook the first one's default rows, including a default `PlacementTiles` list, for stored rows and dropped them, so the check read an empty footprint. Before 0.43.0 an unreadable list counted as the origin cell, which hid the bug.

## [0.43.0] - 2026-09-24

- **Behavior change:** an object without placement tiles reserves no cells. It used to reserve its origin cell. As a result, two such objects (for example, characters that walk the grid) threw "tile-grid-object-cell-occupied" when one loaded or moved onto the other's cell. Now they share cells freely: they don't block placement and don't answer `GetObject(cell)` or NeoScript cell queries. They still render, move, and count toward the map bounds. An object that should block its cell declares a `PlacementTile` at `(0, 0)`.

## [0.42.2] - 2026-09-23

- Fix a generated field's `OnChanged` not firing when a change rebinds the field to another row. For example, NeoScript `this.HeldItemColor = item?.Color` points the field at the item's color row by rewriting the parent row, and the parent reported only an unkeyed change, which field watchers ignore. Every change that rebinds a field now reports that field once: NeoScript Class assignment (including P75 sparse roots and a Partial row's first assignment), `Remove`, and a sibling rebind made from inside another field's `OnChanged`.

## [0.42.1] - 2026-09-23

- Fix saves that fail to load with "P75 sparse instance root … is not reachable through a Class member placement" after a write replaced an instance in place. For example, C# `inventory.Stacks[0] = null`, or NeoScript `this.Stacks = []`. The write kept the slot's row id and dropped the instance, but the rows the instance owned stayed saved with nothing linking them. On reload the loader rejected the first such class row. Every in-place replacement now releases the owned rows the new value no longer links, plus the replaced instance's sparse overrides:
  - C# List entry, Dictionary entry and Class member writes, and static member payload writes.
  - NeoScript assignments to a member, List index or Dictionary key. Nulling a class slot released its linked fields before, but not the sparse overrides written under it.
  - NeoScript List and Dictionary removals and replacements whose entries are themselves Lists or Dictionaries (for example `Dictionary<string, List<Thing>>`), which never released the inner entries.

## [0.42.0] - 2026-09-23

- Add `Writable` member storage (P93). A `Writable` member is writable at runtime wherever its row lives. It is saved under a Save row. Under an Asset or Session row it lives in Session and resets on load.

  ```csharp
  public enum NeoMemberStorage
  {
      Inherit = 0, Immutable = 1, Save = 2, Session = 3,
      Writable = 4,
  }
  ```

- **Breaking:** require project export schema 32. An older SDK refuses a schema-32 export with the upgrade message instead of failing later on "Unknown member storage ordinal '4'".
- A child member now resolves its storage from its declaration and its parent: `Inherit` takes the parent's storage, `Writable` is Save under Save and Session elsewhere, and a concrete storage is itself. Loading, cloning, save serialization, constructor placement, and NeoScript writes all use this one rule.
- A `Writable` member of an Asset row exposes a writable node (for example `NeoMemberIntWritable`). A NeoScript write to it lands in Session. A write to an `Inherit` member of an Asset row still throws.
- A NeoScript write through a variable typed as a `Writable` base class routes to the runtime class's own member storage, so a subclass that narrows the member to `Session` writes to Session.
- A class constrained to `Writable` storage can be placed in both Save and Session.
- A read-only member rejects a `Writable` descendant, the same way it rejects `Save` and `Session`.
- Animation tracks may target a `Writable` leaf. Track eligibility now follows the nearest non-`Inherit` declaration from the leaf up to the clip target, including a child override's `Children` member. Collections, functions, properties, and read-only or static members are rejected as before.

## [0.41.2] - 2026-09-23

- Fix `ArgumentException: Key already in the list` from a NeoScript `Where` over a `List` that matched nothing, or a `Remove` that emptied a local holding a `Where` result. An empty result can be a shared empty array, and 0.41.1 registered its entry member again on the next empty result. Empty results now register nothing, since they have no entries to resolve.
- Keep each empty unordered `List` its own value. Every empty unordered List read back as one shared empty array, so a local holding one could `Add` into whichever empty unordered List was read last.

## [0.41.1] - 2026-09-23

- Resolve localized entries read through a `List` or `Dictionary`. A localized `List<string>` entry stores its text id, and NeoScript returned that id instead of the text when it indexed the list (`Commands[0]`), read a dictionary key, iterated with `foreach`, called `Contains`, `Count`, `IndexOf`, `Where`, or `Select`, or read a `Where` result (also after `Add` or `Remove` on a local holding it). Entry reads now use the collection's declared entry member, the same way a member read uses its own member, so they return the localized text. Entries declared `@settings(format: .Plain)` and literal entries still return their stored text.
- Match localized entries by their text. `Remove(value)` on a List and `Add`/`Remove` on a `Set` over a localized collection compared the script's value with each entry's stored text id, so `Commands.Remove("add pickaxe.stone")` removed nothing. They now compare the text a read returns.

## [0.41.0] - 2026-09-23

- Add `NeoGeneratedWorldObjectValue`, the SDK base of the generated root world object class. Generated `NeoObjectBase` now derives from it instead of `NeoGeneratedClassValue`, so every object, composition child, and layer link inherits world object APIs the SDK adds without a codegen change. Synchronize after the Neo Compose deploy to regenerate `NeoObjectBase`.

  ```csharp
  public abstract class NeoGeneratedWorldObjectValue : NeoGeneratedClassValue
  {
      public bool TryGetGameObject([NotNullWhen(true)] out GameObject? gameObject);
  }

  public abstract partial class NeoObjectBase : NeoGeneratedWorldObjectValue, IReadOnlyNeoObjectBase, INeoWorldObjectValue
  ```

- Add `TryGetGameObject` to world objects, so gameplay code reaches what a grid renderer drew through the object's data instead of searching the hierarchy by path:

  ```csharp
  if (body.Torso.TryGetGameObject(out var torso)) torso.GetComponent<SpriteRenderer>().color = skin;
  ```

  A placed object and each composition child answer with their own GameObject. It is registered before the object's spawn hooks run and stays until its despawn hooks return, including when the renderer is cleared, re-rendered, or destroyed. A tile layer link answers with its target layer's Tilemap GameObject, and an object layer link with its layer's root. Links keep answering inside despawn hooks fired by a clear or destroy. A removed object's own carried links stop answering in the write that removes it, since their tiles leave the Tilemap in that write. It returns false when no renderer currently draws the value.
- Give every nested world object a GameObject. A composition child whose subtree drew nothing (only links, or no children at all) was destroyed, so it had nothing to answer with. It is now kept, empty. It still counts as nothing drawn for its parent's sprite fallback.
- Stop drawing an object's tile layer links as sprites. The renderer also built one `SpriteRenderer` GameObject per tile under any object that carried a `TileLayerLink`, so those tiles drew twice: once in the layer's Tilemap and again as loose sprites. Links are now data only and flatten into their target layer's Tilemap. Code that looked for those per-tile GameObjects under an object will find nothing. Because links no longer draw under the object, a sprite object whose only children are links now draws its own sprite.
- Flatten tile layer links from nested objects. The flattening read only the placed object's direct `Children`, so a link inside a nested part never reached the Tilemap. It now walks the whole composition (up to 32 levels, skipping cycles). A nested link's tiles land at the placed cell plus every `Position` on the way down, the link's own included, rounded once at the end. The link's own `Position` used to be ignored. A disabled link, a disabled object between it and the placed object, or a disabled placed object contributes no tiles.
- Carried tiles follow `Enabled` and nested `Position` writes at runtime. Those writes take the plan-free leaf path, which skipped the grid. The grid now records which of those rows each tile layer's flattening read. A leaf write to one of them drops that layer before value handlers run, so they read the new tiles, then publishes the changed cells so the renderer clears the old ones and draws the new ones. A placed object's own `Position` still moves through the placement API.

## [0.40.0] - 2026-09-22

- Add a sort point to sorting groups (P92). A grouped object now sorts at its authored `SortPoint`, in cells from its origin-cell corner (the same space as `INeoCollider.Offset`), instead of at its root. `INeoSortingGroup` gains the member:

  ```csharp
  public interface INeoSortingGroup : INeoValueReference
  {
      bool SortAtRoot { get; }

      NeoReadOnlyVector2 SortPoint { get; }
  }
  ```

  Generated code from an older schema no longer compiles against this contract. Synchronize to regenerate `NeoSortingGroup`.
- A grouped object's rendered hierarchy is now `root / Sorting Group / Content / children`. The `SortingGroup` component moves from the root to `Sorting Group`, which sits at the sort point. `Content` cancels that offset, so the art stays in place. The root keeps its placement, collider, and behaviour. Grouped composition children get the same pair, measured from the child's origin. Code that finds rendered children by path under a grouped root must add `Sorting Group/Content/`. Ungrouped objects get no extra GameObjects.
- The sort point is live. A `SortPoint` write moves only the pair's two transforms in the same coalesced refresh as other animation writes, and never respawns the object. A variant swap's `SortPoint` applies the same way on a composition child; on a placed object it arrives through the respawn the variant swap already causes. Assigning the object a new sorting group moves the pair to the new group's sort point; assigning null leaves the pair at its last point until the next group. `SortAtRoot` stays as read at spawn. A Position write does not read the sort point.
- Measured in EditMode (`NeoTileGridRendererTests.SortPointPerformance_SpawnMoveAndSortPointWrite`, three sprite children per object, medians of three alternating runs against `main`):
  - Spawn adds 241 B and 15 to 22 µs per grouped object, for example 6.08 → 7.60 ms at 100 objects. Two empty parented GameObjects alone cost about 10 µs and 160 B.
  - A Position write adds no allocation (332 B per write on both) and stays within run-to-run noise.
  - A `SortPoint` write allocates exactly what the store write alone does, 376 B.

## [0.39.10] - 2026-09-22

- Sort rendered objects by their authored sorting order only. The renderer added each instance's rank in its layer's object list, each composition child's index in `Children`, and each object-carried tile's index to the sorting order. Unity compares sorting order before the transparency sort axis, so objects on a layer drew in collection order and never Y-sorted; in Neowyn, flowers drew over the player. A rendered sprite or sorting group now takes its object layer's sorting order plus its own authored `SortingOrder`. Membership rank still orders a layer's `GetObjects()` enumeration; a reorder that moves no placement raises no change. Inserting or removing an entry no longer reports its later siblings as changed: shifting their ranks keeps their relative order, so nothing they draw or answer changes. `NeoObjectLayerChangedArgs.ContentChangedCells`, which existed to filter those reports out, is removed; use `ChangedCells`. Composition children that relied on their position in `Children` to layer must now author `SortingOrder`.

## [0.39.9] - 2026-09-22

- Keep a materialized nested instance's call-site initializers and variant-applied members. 0.39.8 left a stored nested instance to its own replay whenever the outer expansion reached its stable id. When that row sits at the id the outer expansion mints for it, with the same variant selection, it is not an independent construction: it is the outer root's materialized spine (P75 §3.1), and only the outer replay carries the initializers written at the call site (`new AnimationSpriteObject { Name = "Sprite" }`) and the members the variant applies. Replaying the spine alone dropped them, so New Game failed with "Vector3 'Position' has no value" and a destructable's variant swap lost its sprite binding. The outer root now overlays its materialized spines, and a spine owned by another root's footprint is not expanded as its own root. A variant selected on the nested value itself still gives it a recipe of its own, and a write that changes that selection replays the placing root too, so the value leaves or rejoins the outer graph immediately instead of after a reload.
- Remove the overrides stored under a virtual root when the root is removed. A write under a virtual chain stores sparse spine rows and leaves at ids minted from the root's namespace; nothing else owns them, but the root's committed expansion still links them, so reachability kept them alive after the root died. The orphaned spine then replayed without its outer initializers and despawning a destroyed boulder failed with "Sprite has a computed default and cannot be materialized as a literal". Removing a root, by tombstone or direct removal, now removes every row in its footprint in the same store, plus the Session overlay above a removed Save root, along with what those rows own. A Session tombstone over a Save root leaves the Save overrides in place for when it lifts.
- Keep a constructed unordered-list entry through a candidate replay. The allocation sweep proved ownership of an unordered entry by reading its container stamp from the committed stores only, so an entry the replay had just constructed as a Session allocation had no provable parent and was reclaimed; the replayed list came back empty. The lookup now reads Session rows through the candidate's view.
- Verified in Neowyn over the real export: pickaxe hits lower a boulder's Health, swap it Full → Cracked → Broken as it crosses each stage's `MinHealth` (the drawn sprite and the collider follow), keep that state through save and reload (including a stage swap made after the reload), and despawn it at zero with no exceptions logged.

## [0.39.8] - 2026-09-22

- Fix `ToVariant` on a sparse placed object after a save stored one of its constructed children. A write under a constructed nested instance (the sprite child a `PlacedItem` constructs into `Children`) stores that instance at its deterministic id while the list above it stays virtual. On load the outer root's expansion walked the virtual list without probing stable ids and minted a second copy of the child in its own namespace, while the stored row also replayed as its own root; the two disagreed about who answers the child's omitted members, and the next variant application bound the child's init-backed `Sprite` to no row and failed with "has a computed default and cannot be materialized as a literal". The expansion now probes the stable id of every nested instance it reaches, at any depth, and leaves a stored one to its own replay. A stored template copy whose recorded constructor arguments name the outer namespace's child rows keeps its outer remainder, since only that expansion mints those rows.
- Preserve the inner exception when `ToVariant` wraps a materialization failure in `NSGetterRuntimeError`.
- Cut NeoScript interpreter garbage and time on the per-frame paths. Measured on Neowyn's `WorldTime.AddTime` over the real export (Unity profiler, package client): a free-roam tick fell from 19.75 KB and 85 µs to 4.64 KB and 40 µs, a paused tick from 6.02 KB and 23 µs to 1.86 KB and 10 µs, a generated float setter from 3.03 KB and 17 µs to 0.15 KB and 2 µs, and a two-level getter after a write from 10.22 KB and 41 µs to 3.12 KB and 20 µs.
  - A NeoScript field assignment resolved its target member by re-merging the class's whole instance schema on every write (2.8 KB and 12 µs each); it now uses the client's cached per-class surface lookup.
  - Generated scalar setters (`Set` on number, string, bool, vector, colour, file, enum, lookup, dialogue-lookup and decimal nodes) store the leaf in place when the committed row allows it, the same path NeoScript assignments took since the leaf-write change, and build a write plan only when they must. A leaf that a constructed graph read while it expanded (an initializer that copies it) is a replay dependency of that graph, so both paths now leave it to the plan, which re-expands the dependents; the NeoScript path previously stored such a leaf without replaying them.
  - Getter frames execute with the client's shared immediate options, so a nested getter reuses the caller's expression handlers instead of allocating two closures and a context fork per evaluation.
  - The executor's frame loop, pointer evaluation, function-call evaluation and the class-member write target no longer declare lambdas in their hot methods; the C# compiler allocated those closures on every call whether or not the deferred, paused or plan branch ran. Nested-block continuations, action-call frame names, deferred native suspension and the plan-backed write moved into their own methods, and a nested block that settles synchronously returns its result directly.
  - Getter memo read lists and per-row key sets are pooled across the forget/re-record cycle a write causes, `if` conditions evaluate their boolean expression directly instead of wrapping it in a pointer and operation, two-operand numeric arithmetic folds without operand arrays, a static binding read builds its dependency key once per member, a direct `Invoke` reuses its synthetic call-site pointer, the receiver-generic environment cache is created on first use, and each non-generic NSFunction shares one terminal normalizer instead of closing over every invocation's context.

## [0.39.7] - 2026-09-21

- Reuse complete local Class graphs when replacing owned data or adopting an object into a grid. Stored field changes and container membership no longer rerun a constructor solely because its old footprint contained those rows. Sparse/default-backed graphs, changed construction recipes, external content, and actual constructor dependencies still replay.
- Track constructor-replay allocations and wrappers within the replay scope instead of snapshotting or scanning all Session values. Reclaim temporary graphs on failure as well as success, preserving unrelated Session state.
- Charge NeoScript Class clones against their own prepared rows and reject resource-budget overflow before publishing the clone. Cloning no longer snapshots and rescans unrelated Session state.
- Allocate NeoScript construction bookkeeping, row-alias indexes, and read-only local-binding sets only when needed. Nested evaluation contexts share existing invocation state through a shallow fork and persistent call frames; schema consumers reuse the client's inheritance cache.
- Add separate construction, indexing, overlay, and cleanup profiler samples. Neowyn verification records matched whole-frame and allocation measurements; remaining startup, equipment, and sandbox performance work stays tracked in issues #178, #183, and #184.
- Memoize NSProperty getter results per receiver row. Each evaluation records the rows and grid cells it read; a commit drops only the entries that read a changed row, a write to a grid, tile, or object row drops the entries that queried a grid, and a static binding change drops everything. A memoized result evaluated under NSProperty dependency capture reports the same reads the evaluation would have, so C#-side invalidation is unchanged. Results that construct Session rows are never kept.
- Prove a freshly constructed graph unreachable from its indexed parents before walking the whole Session store when adopting or moving it into a grid. Index class-owned roots per ownership for the reachability walk, and resolve only the static members that can be bound to a child instead of every static in the schema. Placing a plant previously walked every Session value twice per spawn.
- Reuse the committed list node and variant graph nodes during constructor replay instead of recreating them, index generated wrappers and declaring members by value id, cache the generic-signature check per function, and reuse the executor's expression context across immediate calls.
- Cut NeoScript per-call overhead. Immediate calls reuse a single client-wide execution option set and its expression handlers instead of building closures and continuation state per call; loop bodies reuse one scope across iterations; fallthrough, break, and continue results are shared singletons; a normalized return value that is already the executed value reuses the execution result; trailing-default filling and diagnostic subjects allocate only on the error path; primitive literal pointers cache their unwrapped value; runtime dispatch caches key on a tuple instead of a concatenated string; and read-only members materialize their declaration default row once per declaration instead of on every read.
- Rebuild the authored ownership map when a value partition loads or unloads. A world grid's Save-declared placed objects are unreachable from the main map until their partition merges, so a prebuilt placement (a boulder placed in the seed) stayed classified as Asset and every write to it failed with "not save-owned" even though the save file held it.
- Memoize top-level NSProperty computes on a row-backed receiver, and keep memoization on under dependency capture (animation segment sources, nested constructors): a hit replays the value ids the evaluation reported, so a capture records the same dependency set either way. Reuse each property node's grid-read recorder across evaluations instead of allocating one per read.
- Replace a bound scalar child at its stable id when NeoScript assigns a field. The write path cloned the parent row twice and recommitted it with a new `updatedAt` on every scalar assignment, which recommitted the whole clock row three times per world-time tick and republished it to every subscriber; generated setters never did this.
- Store writable-value subscriptions as a handler list per value id and publish over a pooled snapshot. A multicast delegate copied its whole invocation array on every subscribe and unsubscribe, which sixty animation tracks sharing one facing dependency turned into O(n²) churn on every re-resolution. Reentrancy semantics are unchanged.
- Cut allocation in the write pipeline: placement validation reuses pooled scratch sets, collects placement parents without an iterator, and caches world-kind lookups per class; lookup caches keep their object and tile layer ids until a structural or partition change, and object-move bookkeeping allocates lazily; commit scratch (changed rows, previous containers) and getter-memo invalidation scratch are pooled; a generated setter allocates its write plan only on the branch that commits; delegate call frames are tuples, with member names spelled out only in cycle and depth error text.
- Return a localized string member's template at a bare member read instead of formatting it. Formatting a template that expects arguments logged a warning on every read and returned the template anyway; consumers that hold arguments (NeoDialogue) still format explicitly.
- Check the generated-class wrapper cache before building a replacement node tree when an NSProperty returns a class value, so a read that repeats every frame (the equipped item, the placement target) allocates nothing after its first resolution.
- Store leaf writes in place. A scalar replacement at a stable id (number, string, bool, vector, colour, file, sprite, or an enum/lookup selection) whose row keeps its type, class, container, map key and source, and has no grid, tile, object, layer or link ancestor, no longer builds a write plan, searches for candidate replays or walks placement validation. It stores the row, bumps the write revision, forgets the getters that read it and publishes the same per-row change, container and save notifications a committed plan would. Generated setters and NeoScript field assignments both take this path, and assigning the value the store already holds writes nothing. First writes over sparse defaults, class references, collections, payload rows and anything beneath a world placement still commit through the plan.
- Stamp `createdAt`/`updatedAt` as numeric timestamps end to end. Every write formatted `DateTime.UtcNow` to ISO-8601 and parsed it back once or twice.
- Keep NeoScript row shapes across evaluations. The client owns one shared unwrap cache, reverse index and per-row key index; getters, functions, setters, delegates and actions evaluate against it, so a record or array read every frame keeps one CLR identity instead of being rebuilt per evaluation. Each store change patches or evicts the rows it touched (including silent plan rows and containers); a schema reload, save load, partition load or unload, virtual re-expansion or replay reclaim drops the caches, and a constructor replay evaluates against a private context. Fresh contexts bind their root and receiver in place instead of forking twice, and the per-row refresh reuses scratch collections and a cached alias-index delegate.
- Skip the placement-parent index for leaf rows; only records and arrays link children.
- Give placement its own write API. An object's Position and a tile's Cell are the only scalar members the grid indexes read, so generated setters and NeoScript assignments to those members now call `NeoMemberClassWritable.SetPlacementValue` (through the new `NeoGeneratedTypesSupport.SetPlacementVector3`/`SetPlacementVector2Int` funnels and their `OrClear` variants) instead of the plain scalar setter. An object's Position is validated against the loaded grid indexes and stored in place: a move that stays in its cell allocates nothing beyond the row, a move that changes cell patches only the moved footprint and its projected tiles, and a collision or non-finite position leaves the store and every index untouched. A tile's Cell still commits through the plan, which rebuilds the layer.
- The plain leaf write no longer walks the placement-parent index looking for a grid, tile, object, layer or link ancestor. Scalars beneath a world placement that the indexes do not read (an object's Enabled, a layer link's order) store in place like any other leaf.
- The write plan drops its runtime-leaf branch. A Position written as a raw row rather than through the placement API — `SetWritableValue`/`SetWritableValues`, and the bound vector-component wrappers that commit through them (`obj.Position.y = 1f`) — validates structurally and rebuilds the affected layers, as it did before 0.39.7.
- Animated `Position`/`Cell` writes route through the placement API. A clip applies each animated leaf on its owner node, so a track on an object's Position (written whole, or composed from `~partial` field writes) now patches the grid indexes, raises the same `PositionsOnly` change a generated setter does and drops the grid-dependent getter memo, instead of storing a scalar the indexes never see.
- Generated code must be regenerated: Neo Compose emits the placement funnels for `Position` on the `NeoObjectBase` family and `Cell` on the `NeoTile`/`NeoPlacementTile` families, and the codegen contract hash changes with it.

## [0.39.6] - 2026-09-21

- Validate an isolated object insertion against the cached occupied cells and update that index in place. Multiple existing layer links remain supported. Unrelated object geometry and tile indexes are retained; compound writes and objects carrying tiles still use full validation.
- Expose `NeoObjectLayerChangedArgs.ContentChangedCells` for spatial gameplay listeners. Sorting-only sibling changes still update render order through `ChangedCells` and `ChangedInstances`, but no longer invalidate unchanged NeoScript placement queries or plant neighborhoods.
- Use indexed declaration/parent lookup when resolving generated classes, and index runtime member/function dispatch by class. Repeated local reads no longer search unrelated saved objects or scan the same inherited schema.
- Refresh only the CLR aliases of the row being written instead of snapshotting every alias in the NeoScript context. Read scalar rows directly without allocating object-identity cache entries; structured aliases, localization and storage boundaries retain their existing behavior.
- Compare bound delegates by member and receiver identity. Repeated inventory initialization recognizes an unchanged listener instead of removing and adding it through the write pipeline.
- Consume direct `NeoCellPattern` transform arguments to native grid queries without constructing temporary Session graphs. Standalone patterns still materialize normally, and native object queries reuse cached placement records without constructing intermediate generated C# views.
- Allocate expression-resume bookkeeping only for execution that permits deferred calls. Immediate calls keep the same evaluation order and effects without retaining unused continuation results. Add profiler samples for NeoScript functions and constructor replay phases.

- Reject a variant swap that changes an already placed object's occupied cells before publishing any writes. Detached variants remain unrestricted, and visual size may change independently of PlacementTiles. Growth and regrowth no longer need position compensation.

- Preserve runtime storage when projecting a computed class through a read-only interface. Runtime-constructed shop entries now retain constructor-supplied lookup values instead of trying to recreate computed defaults as asset literals.
- Ignore dependency notifications for generated receivers whose backing row has been removed. Despawning a plant can invalidate its grid queries before its view is retired; callbacks must not re-evaluate the deleted receiver.
- Validate lookup-set selections against unordered collection membership as well as ordered arrays. Nightly per-plant prestige grants can now record an item from the unordered catalog without rejecting its valid ID.
- Render collider-only composition children with their authored size, offset, trigger flag and visibility. Bed sleep triggers and lower furniture colliders previously disappeared because children without sprites were discarded.
- Reuse cached generated objects before registering new member nodes. Repeated renderer/native lookups previously left cached views outside the refresh registry; changing a boulder variant then exposed disposed collider children.
- Update sorting in place when adding or removing an unordered object shifts sibling ranks. Keep sibling GameObjects, controllers and animation state so neighboring plants can display score-change emotes.
- Resolve lookup collections inside sparse constructed values, including storage inventories whose save parent has no materialized child binding.
- Cancel pending editor post-sync work when entering Play Mode and resume it in Edit Mode, keeping navigation baking out of a running game.
- Prefer a grid placement link whose storage permits the write. An immutable scenery link can share a rendered layer with a Save link without receiving new sandbox objects or hiding them from the Save link's collections. Retain tile overlays for class-level immutable sources when no mutable link exists and the tile collection does not explicitly restrict storage.
- Convert NeoScript computed list and dictionary results into their declared C# entry types. Trait lists now expose generated plant-trait wrappers instead of raw evaluator dictionaries, including nested collections and nullable entries.
- Resolve generated class factories from the effective runtime class, including classes supplied by a closed generic member or declaration default. Preserve that class when cloning an implicit object into a detached graph, so inventory default data retains its concrete type.
- Keep a foreach snapshot's collection ownership for unchanged authored entries. Save-backed world tiles can now be converted while iterating their layer without being mistaken for immutable asset tiles.

## [0.39.5] - 2026-09-20

- Read omitted optional Class fields with explicit null defaults consistently in NeoScript and generated C#. Keep receiver member metadata when unwrapping nested records so Partial payloads retain absent fields instead of inheriting defaults. This fixes plant harvest tooltips on sparse authored growth stages.

- Keep the NeoScript `ToVariant` receiver in the client-owned member graph. Disposing its temporary wrapper previously disposed cached children shared with a live object, causing subsequent reads of placed inventory data to fail after variant refresh. Preserve the caller and its saved state across repeated variant applications.

## [0.39.4] - 2026-09-20

- Preserve Save/Session ownership across generated read-only views, NeoScript delegate arguments, class field writes, and unordered-list membership. Explicitly writable fields on immutable parents write only their own storage; Session actions and callbacks remain Session-only.
- Preserve closed generic bindings for computed class results, constructor validation, and virtual collection entries. Normalize stored vector and color constructor arguments through the shared structured-value readers, including collection arguments.
- Keep typed action literals when clearing listener sets and convert single lookup assignments to the selected asset identity without cloning it.
- Release owned sparse children when class slots become null, evict null objects from evaluator caches, and dispose stale class wrappers. Restrict virtual reachability roots to storage boundaries so transfer/crafting saves reload without orphaned quantity watchers. Detached Session clones retain the constructor inputs they need after their Save source is removed.
- Resolve global NeoScript roots lazily, use indexed ownership candidates, and compare ordinary typed row payloads without JSON serialization. Row-only NeoScript construction avoids temporary generated wrapper trees. Local listener changes and complete equal overlays no longer rebuild unrelated constructors; actual dependencies still invalidate.
- Replay independent nested leaf constructors in their original ID namespace when equipment changes. Keep unchanged character layers and wrapper identities; preserve call-site fields, saved overrides, constructor evaluation order, and conservative enclosing replay for dependent or side-effecting constructions. Class identity/field dependencies no longer treat ownership/type metadata as whole-object reads. Install each prepared nested expansion once during replay.
- Limit placement validation to owning geometry edges while validating changed replay outputs. Suppress duplicate unchanged-parent notifications in child writes, skip orphan scans with no writable removals, and share reachability across removed children.
- Prepare typed field callbacks when registering on Mono to avoid a first-notification JIT hitch. Equipment changes in Neowyn fell from 125–132 ms and about 50 MB per repeated switch to 2.6–4.3 ms and about 0.7 MB. These are Editor measurements, not a universal frame-time guarantee; IL2CPP was not measured.
- Update the rig smoke script for format-2 manifests. Add inventory/equipment measurements and live visual regression checks. These changes comprise SDK PRs #177, #179, and #181; companion generated-binding fixes are in Neo Compose #992.

## [0.39.3] - 2026-09-19

- Record a delegate constructor argument's absent instance target as JSON null. A member target bound to the row that declares it stores a null `valueId`, but the writer emitted it as a string token holding null, which the reader refuses — so replaying a sparse instance such as `new LayerSortingTrack(selector: this.SelectSclera)` failed with "NeoDelegate member target 'valueId' must be null or a non-empty string."

## [0.39.2] - 2026-09-19

- Close a generic instance's constructor parameters through the member that declares it when the save reachability sweep types its arguments. Only List and Dictionary rows carry a `genericBindings` stamp, so loading a save holding a `ValueWatcher<int>` used to fail with "Generic NSFunction type '...' is unbound for this receiver."

## [0.39.1] - 2026-09-19

- Resolve a sparse override member's `enumId`, `classId`, `entryMemberId`, and `keyEnumId` through its `extendsMemberId` chain, matching the web resolver. A subclass override such as `public override readonly ItemType Type = .Garden;` is stored without `enumId`, and loading it used to fail with `ArgumentNullException: key` from `NeoClient.TryGetEnum`.
- Give every constructor collection argument its own array, so two rows that both store an empty list no longer share one origin key. Replaying a second empty-list instance — a `NeoCellPattern` with no offsets, for example — used to fail with "Key already in the list".

## [0.39.0] - 2026-09-17

- Execute NeoScript object initializers as construction followed by ordinary assignments, including property setters.
- Preserve the receiver and completed assignments across deferred calls, and keep initializer expressions in the caller's scope.

## [0.38.0] - 2026-09-16

- Read raw tile placements with `Cell` and execute compiler revision 15, including `NeoTile.TryConvert<T>()` and dynamic target conversion.
- Preserve tile row identity during conversion and reuse one Unity tile asset per class.
- Keep object footprints in `List<NeoPlacementTile>`, with an independent class and their original `Cell`. Reject rendered tiles in footprint lists.
- Resolve native grid queries from constructor-created virtual objects before grid content is first accessed, using their existing placement ownership.
- Validate placement writes through the shared data layer and notify rendering after completed batches, including list mutations and remote changes.
- Spawn constructed objects with `TrySpawn(cell, obj)`, preserving their identity and ownership. Remove class/value spawn overloads and the object class-swap APIs; use real `ToVariant` methods for variants.
- Return generated values from flattened grid queries. Remove the public `NeoResolvedTileInstance` and `NeoResolvedObjectInstance` snapshots.
- Keep unordered list mutations visible to aliases, counts, and foreach loops, including whole-list assignment.

## [0.37.0] - 2026-09-15

- Read and write authored `NeoCellPattern` system-class values through the existing SDK type, including List entries and generic fields. Keep its constructors, indexer, and enumeration APIs.
- Execute NeoScript pattern factories and transforms, and bind placed-object grid queries to their owning grid with cell-based change tracking.
- Generate Box, Rect, Cross, and Ring offsets directly in their existing order, with work proportional to the result size.
- Replace `includeCenter` and `includeOrigin` with `NeoCellPatternExcluding`. `Line` now includes the origin by default; pass `excluding: NeoCellPatternExcluding.Center` to retain the prior default behavior.
- Execute NeoScript base function and getter calls on their selected ancestor with the original receiver, including deferred and native calls.
- Preserve nullable generic function arguments and returns through runtime binding.
- Read compiler revision 14 and unbound `Set<T>` type information, including foreach and localized enum-set interpolation.

## [0.36.10] - 2026-09-15

- Apply live sprite `SortingOrder` writes without respawning, preserving the layer and composition base when offsets change or reset to null.

## [0.36.9] - 2026-09-14

- Cache animation segment content until a value it read changes. Unrelated position and animation-output writes no longer re-evaluate every segment getter.
- Refresh composed animation rendering once per completed frame, synchronously before returning.
- Reuse animation target views, evaluator records within a frame, and schema placements. Skip unchanged class-member rebuilds after scalar writes and escape-graph scans when a getter creates no temporary objects.
- Resolve NeoScript lookup selections in their target collection storage so sparse config updates, including character facing, reach animation getters.

## [0.36.8] - 2026-09-14

- Bind stored method-group defaults to their enclosing instance during construction, including separately initialized animation tracks. Preserve those receivers when replaying sparse saved constructors.
- Honor declared Save/Session storage in NeoScript member reads and object-layer rendering so character config and position updates reach the same runtime instance.

## [0.36.7] - 2026-09-14

- Bind NeoScript instance method delegates to their character or object when created, matching the web evaluator. Animation selectors such as `SelectAttackItem` and `this.SelectAttackItem` retain their receiver when stored and invoked later.

## [0.36.6] - 2026-09-14

- Render sprite objects with missing or destroyed images without crashing.
  Keep their renderer available for later sprite assignments, including writes
  during spawn hooks. Refresh scale and sprite-bounds colliders when sprites
  change, mirror collider offsets when flipped, and disable bounds colliders
  while no image is present.
- Preserve shared constructor inputs when saving runtime-created objects,
  including live-save patches and garbage collection. Saving no longer keeps
  stale links to session-only fields; those fields rebuild from their defaults
  on reload without resetting the running game's state.

## [0.36.5] - 2026-09-14

- Fix constructor replay failing on exported null fields in class defaults,
  such as Neowyn's animation track OffsetEndIndex. Infer the null row's
  carrier from its declared member type before cloning. Required fields and
  non-nullable actions still reject null.

## [0.36.4] - 2026-09-14

- Fetch a full export when project.json no longer matches the cached sync
  revision, such as after a Git revert. This prevents incremental updates from
  retaining obsolete sparse rows beside packed children. Duplicate value IDs
  remain an error. Rebuild the local sync cache once to repair files already
  affected by this bug.

## [0.36.3] - 2026-09-14

- Resolve inherited collection targets on sparse lookup overrides so generated getters can read selections such as tile-layer sorting layers. Preserve omitted target fields when exporting overrides.

## [0.36.2] - 2026-09-14

- Preserve multi-select lookup arrays with one selected item during NeoScript reads, including inherited selection metadata. Single-select lookups still resolve their selected value.

## [0.36.1] - 2026-09-14

- Resolve omitted fields on stored classes from their literal declaration defaults, including NeoScript reads. Explicit overrides, null values, and partial classes retain their existing behavior. Default projection reuses the indexed load pass and virtual graph without inventing constructor provenance.

## [0.36.0] - 2026-09-12

- Synchronize C# files named after their generated types from the matching web export. Track stable identities in the local manifest to preserve Unity GUIDs through renames and name swaps. Write and import only changed code, preserve Unity metadata, remove obsolete generated files, and repair missing or edited outputs using a local integrity manifest. Requires the server export that returns `generatedFiles`.
- Keep generated types and handwritten partial extensions in their existing assembly.

## [0.35.3] - 2026-09-11

- Reduce project JSON deserialization allocations and parse resource-backed project JSON off the main thread during play on supported platforms.
- Speed up client preparation with indexed value inference and wrapper cleanup.
- Render world grids with an 8 ms cooperative frame budget by default, retaining explicit tile and object limits and avoiding unnecessary frame waits.

## [0.35.2] - 2026-09-11

- Skip materializing declaration defaults for unimplemented post-sync callbacks. Synchronize the HelloWorld screenshot-grid source and bundled export.

- Await client initialization during editor post-sync validation so generated projects receive a fully initialized client.

## [0.35.1] - 2026-09-11

### Added

- `NeoLoader.Load` replays constructor defaults across frames on the Unity main
  thread and accepts an optional cancellation token. The client is returned only
  after replay and validation complete. Callers must await the load; synchronous
  completion is no longer assumed. Generated client loaders forward cancellation.

### Fixed

- Live save updates received while initialization yields are buffered and applied
  before the client is returned. Cancellation and failures detach the temporary
  listener.
- Class-backed grid tiles and sparse layer settings read declaration defaults
  instead of unrelated stored declaration values. Explicit layer overrides still
  win and remain writable. This restores Neowyn grass sprites and smart-tile rules
  and places the boulder on its configured Foreground sorting layer.
- Sprite reflection resolves the nearest generated property declaration when a
  derived type hides an inherited sprite projection with a different return type.

## [0.35.0] - 2026-09-11

### Changed

- **Breaking:** generic bindings provide types and nullability only. Literal and
  computed defaults come from member declarations and their inheritance chain.
  Regenerate C# types after exporting the migrated project. Required members
  without declaration defaults now require constructor arguments.
- Construction no longer invents empty Class, white Color, or zero Decimal
  defaults. Nested literal defaults must satisfy every required descendant and
  preserve required-constructor provenance.
- Writes through an unbound Class require valid parameterless construction.
  Otherwise, construct and assign the Class before writing its members.

### Fixed

- Generic default conversion preserves prepared initializer identity and inherited
  defaults. A null default carrier inherits an available base declaration default;
  a literal `{ value: null }` remains an explicit nullable default. Existing
  virtual instances remain writable through clone-on-write.

## [0.34.1] - 2026-09-10

0.34.0 was never published; its notes are included here.

### Changed

- **Breaking:** compiled NeoScript bodies must be stamped at compiler revision
  13 exactly. The runtime no longer accepts a range of older revisions or an
  absent stamp, and the per-instruction minimum-revision scan is gone: a stale
  or unstamped body is rejected before execution with a message naming the
  revision to re-export from. Deployments recompile their whole fleet on a
  revision bump, so every executed body carries the current stamp.

### Fixed

- Sparse constructor replay defers computed children for the whole replay, not
  only for rows in the temporary Session graph it publishes. An implicit
  construction delegating to its placement declaration's authored default, and a
  variant-stamped root resolving its variant graph, both reach asset rows, which
  no longer materialize an initializer-backed default as a literal.
- Ownership-scoped reads fall through to asset-owned virtual rows the same way
  they already fall through to authored asset rows. Answering an asset-scoped
  read with a Save- or Session-owned row stays refused.
- A grid layer the grid declares but nothing links binds to its layer class
  defaults instead of failing the whole grid. Writes to it are still refused
  with `tile-grid-layer-link-missing`, and a layer the grid does not declare at
  all is still refused at bind time.
- Creation data records a row-backed constructor argument as its row id rather
  than the row's contents, so replaying an instance built at runtime — including
  `ToVariant` back to the base variant — rebuilds it from the row it was
  constructed from.
- Nested values created during sparse constructor replay wait for their computed
  children before the SDK binds them, fixing Neowyn project initialization.
- Fully sparse constructed values replay inherited initializers and computed
  children with their recorded constructor arguments and collection ownership.
- Generic ownership traversal distinguishes owned aggregates from Lookup targets
  using the member's closed type in its containing instance.
- Empty localized member strings expose no localization ID.

## [0.33.0] - 2026-09-05

### Changed

- Editor exports require the published head generation and logical revision from
  the server. Snapshot requests now take `NeoComposeProjectReadBase` after the
  snapshot IDs. The editor retries the complete export when publication changes,
  including empty deltas and cached snapshots, before writing files or saving its cursor.

## [0.32.3] - 2026-09-05

### Fixed

- Post-sync validation resolves authored constructor arguments before runtime
  stores exist, fixing the load-time null reference in generic aggregates.
- Sparse construction preserves closed generic bindings, optional defaults and
  nulls, immutable authored instances, and concrete children of abstract slots.
- Variant graphs resolve their target type before replay. Apply receives its
  source argument, references retain lookup-row identity, and applying a variant
  to a freshly constructed value does not recursively rerun Initialize.
- NeoScript boolean operators short-circuit; sprite and audio references use the
  same conversion for constructor defaults and assignments.
- Detached authored rows do not execute constructors during load.

## [0.32.2] - 2026-09-05

### Fixed

- Full Unity exports allow up to five minutes for paginated snapshot reads and
  C# generation, instead of failing at the ordinary 30-second request timeout.
  Other API requests retain their existing timeout.

## [0.32.1] - 2026-09-04

### Fixed

- Object placement preserves constructor-settled values and source identities
  when cloning sparse authored assets, including nested children.
- Nested constructions persisted at virtual child IDs reload through their
  typed Class placements. Replay queues each root when its parent is available.
- Read-only Save recovery preserves writable overrides reached through sparse
  paths while removing stale read-only values and their orphaned subtrees.
- Constructor-settled aggregate arguments use durable virtual child IDs and
  retain their row identity in the replay evaluator, including storage ownership.

## [0.32.0] - 2026-08-31

### Added

- Read P76 packed subtree storage. A member value whose owning member resolves
  to `.Packed` no longer ships as its own entry in `values`: it rides inside
  its parent row's stored content as a `{"~packed": {…}}` envelope at the
  position that previously held its child-id string. The reader expands that
  physical row set into the logical one once, where the row set is assembled,
  so `TryGetValue`, generated class members, lists, dictionaries, ownership
  walks, and the evaluator see exactly the rows a `.Sparse` export would have
  produced. A packed child keeps its required logical `id`, its provenance,
  and its own timestamps; the envelope omits the id only at positions whose
  identity the child derives, and a stored copy of a derivable id is rejected
  as corrupt rather than trusted.
- `NeoSubtreeDistributionKind` and the `NeoSubtreeDistribution` automatic
  table, mirroring the web's single decision point for where an unset member's
  value lives. `Member.Distribution` resolves the nearest explicit setting on
  the member chain and falls back to that table. **Absence is the automatic
  state, not `Sparse`** — it survives serialization, inherits through
  overrides, and follows the closed binding for a substituted generic slot.

### Changed

- **Breaking:** require project export schema 31. An SDK at 30 has no reader
  for a packed envelope and would treat the child position as malformed or
  simply absent, silently dropping the entire subtree beneath it — an
  animation frame's `Index` and `Value`, an object's `Position` and `Sprite` —
  and rendering it as missing content rather than as a load error. The
  exact-match gate turns that silent data loss into a refusal, so a schema-30
  export is now rejected before anything is constructed.

## [0.31.0] - 2026-08-30

### Changed

- **Breaking:** require project export schema 30. Runtime `project.json` no
  longer embeds localization authoring records; compact locale metadata and
  separately shipped locale contents remain available.
- **Breaking:** compile animation segment tracks only through their canonical
  `Selector` delegate. The retired `Child` lookup and its placement-provenance
  compatibility path are no longer accepted.
- Read tile-grid link positions and collider definitions through the canonical
  `Offset`, `Size`, and `IsTrigger` member names.

## [0.30.0] - 2026-08-29

### Changed

- **Breaking:** the project export schema version is now 29 and consolidates
  record-shape booleans and persisted string unions into append-only numeric
  enums across classes, members, interfaces, generics, list indexes, and
  column settings. The reader strictly rejects removed field names, string
  enum values, and unknown ordinals so mismatched exports fail before runtime
  construction. An older SDK that bypassed the schema-version gate would
  silently treat abstract, sealed, static, read-only, required, and other
  declarations as their default states. Re-export from a matching web release.
- Resolve omitted override fields through each member's inheritance chain
  while preserving an explicitly authored zero ordinal. C# consumers read the
  ordinary PascalCase properties (`Storage`, `Access`, `Modifier`, `Selection`,
  and peers); nullable wire state remains private. The resolved shape is cached
  once per project load and shared by runtime consumers.

## [0.29.2] - 2026-08-27

### Changed

- **Breaking:** require the current export's `variantFolders`,
  `internalRecordRelations`, and dictionary `keyKind` fields. Layer links now
  resolve their target only from `internalRecordRelations`; a `layerClassId`
  payload key no longer participates in resolution.
- **Breaking:** remove the unused public
  `NSGetterEvaluator.Context.FunctionCallHandler` delegate and its optional
  `Context` constructor parameter, the unused `snapshotHash` save fields, the
  `ProjectData.tileGridContents` detector, and the obsolete public
  `Schema8SaveEnvelopeConverter<T>`.
- Reject a missing, malformed, older, or newer project export schema version
  before deserializing its polymorphic records. The schema-8 field-name scan
  no longer walks every project and save payload.

### Fixed

- Preserve an explicit null written to an optional NeoDelegate instead of
  resolving its declaration default again. Generated getters and the runtime
  wrapper now distinguish a present null value row from an absent row, and
  required delegate setters reject null.

## [0.29.1] - 2026-08-27

### Fixed

- Replay every stored P75 placement, including constructor-settled aggregate
  arguments, placement-member defaults, inherited constructor settlement, and
  nested animation and tile-grid values. Readers no longer require the retired
  duplicate body key to find those rows.
- Preserve closed generic bindings while replaying constructor and named
  variant provenance. A stored instance may keep a different concrete generic
  binding from the placement that contains it without resolving members
  against the placement's type arguments.
- Keep sparse writes and generated getters on the canonical virtual child id
  across unordered-list, layer-link, animation, and tile-grid paths.

## [0.29.0] - 2026-08-26

### Changed

- **Breaking:** the P42 structured-leaf field-override envelope key is now
  `~partial` rather than `$partial`, and the project export schema version is
  now 28. Convex reserves `$`-prefixed field names in every serialized
  position, so the old spelling could never cross the wire as a structured
  object; `~` is printable ASCII and illegal in a NeoScript identifier, so it
  keeps the collision-proof property `$` was chosen for. The envelope key is
  the only thing separating a field override from a whole-leaf record
  (`{"fileId": …}` is a valid whole sprite value), so an SDK at 27 would read
  a new-spelling override as a plain object row rather than failing — the
  exact-version gate is what turns that into a refusal. Re-export from a
  matching web release.

### Fixed

- Load a project whose value partitions carry P75-collapsed rows. A world-grid
  member inside the root tree auto-loads its partition, and the eager per-row
  replay resolved `root` before Assets/Save/Session were assigned, throwing on
  every sync of a project with a stamped partition row. Partition loads now
  merge their rows and defer replay to the constructor's own full pass.
- Accept a sparse root whose replay omits a required member the materialized
  rows supply. Both constructed-graph gates — nested row validation and the
  root completeness assert — relax that check during replay and only then,
  which is the merged completeness the collapse verifier proves.
- Resolve a collapsed member from a generated getter. NSGetter member dispatch
  concluded from an absent stored key without consulting the virtual index, so
  reading a collapsed member threw `Missing key`; the absent-key arm now
  resolves the deterministic virtual child id.
- Stop the writable-store reachability sweep from reporting a write under a
  virtual container as unlinked, which the collector would then delete.
  Ownership switches at declared member boundaries rather than being stamped
  from the root, virtual ids seed their own ownership's sweep, and link edges
  carry the member resolved from the parent's class schema, so dictionary
  containers enumerate their entries.
- Mutate a collection whose receiver's key collapsed. `root.Save.Inventory
  .Add(...)` failed with "not backed by a Neo value row" because the mutation
  reverse-mapped a payload a virtual read mints fresh; the Lookup arm and the
  generic `keyOf` arm now resolve receiver and schema key stored-body first,
  then the deterministic virtual id the write materializes under.

## [0.28.0] - 2026-08-25

### Added

- Resolve P75 sparse instance values: an instance row may omit members its
  declaration still supplies, and reads, writes, and unsets under an omitted
  member resolve through the deterministic virtual child id the web derives
  the same way, so a sparse root stays sparse instead of materializing. The id
  derivation is pinned by cross-runtime parity literals, including the
  `<inline>` sentinel for an id-less member.
- Stamp creation provenance at runtime construction: constructing a declared
  Class value records the constructor pair it ran (an explicit null id for the
  implicit `new()`, plus the evaluated arguments), and variant construction
  records the variant it was built from, so a runtime
  `Variants.X.Initialize()` replays through that declarative layer instead of
  freezing the row at its construction-time values.
- `NeoSmartTile.ToRuleTile` gains an optional trailing `selfTileClassId`
  parameter (source-compatible) so a converted tile can match itself by class
  id.

### Changed

- **Breaking:** the project export schema version is now 27. Exports must be
  regenerated from a matching web release: an SDK at 26 cannot resolve omitted
  instance rows or their constructor/variant replay provenance, so it would
  read a sparse root as a bare one and must refuse the export before loading.
- Scope live invalidation to the roots a patch actually reaches. A live-content
  message replayed every instance root, which is O(instances × expansion) for
  a message that usually touches one row; expansion now records its footprint,
  so untouched roots keep their index entries and live wrappers and a replay
  no longer publishes change events for rows it is about to reclaim.
- The commit warning points callers at `FindUnlinkedSaveValueIds` before the
  destructive garbage collector.

### Fixed

- Follow the virtual index as a garbage-collection reachability edge. A write
  under an omitted Class member links no key into the parent body, so the
  sweep judged every such override unlinked: `RunGarbageCollector` deleted the
  user's write and the value silently reverted, and `FindUnlinkedSaveValueIds`
  reported a P75 write as save corruption.
- Resolve sparse rows in the three paths that read raw bodies directly. The
  generated `property = null` setter no longer no-ops on a constructed
  instance, an unordered-list assignment lands at the deterministic virtual id
  instead of minting a random one (or throwing "static record cannot gain new
  keys" on an Asset-owned root), and animation `Duration`/`Frames`/`Index`/
  `Value` resolve body-first-then-virtual, so segments that omit a duration
  contribute their frames and sparse frames stop clearing their channel.
- Materialize a NeoScript write to an omitted member at the deterministic
  virtual id with its `classId` stamped, instead of minting a random id whose
  read returns null — which dropped the constructor-installed listener set
  behind an `NSAction +=`.
- Release the stale wrapper for an id that flips from materialized back to
  virtual during expansion, so the first read after a variant apply no longer
  returns empty while storage is correct, and a rebuild that mints new rows at
  the same ids no longer reuses a disposed child wrapper.
- Preserve the virtual layer when a variant is cleared back to Base.
  `instanceVariantId = null` is dropped by serialization, and it was the row's
  only eligibility marker, so the instance lost its whole virtual layer on the
  next apply; the clear now preserves or establishes the constructor pair.
- Answer an ownership-scoped read only from a matching ownership. The virtual
  fallthrough ignored the requested ownership, so an Asset-scoped read could
  be served a Save-owned row.
- Match smart-tile `This`/`NotThis` on the tile's own class id rather than
  Unity's `TileBase` reference identity. Built-in neighbors compare the cached
  per-placement asset, so two placements of one tile class never matched and a
  shipped game bordered differently from the web editor. Callers with no class
  id keep the Unity built-ins.

## [0.27.0] - 2026-08-19

### Added

- Evaluate NeoScript collection `Count` property/call IR, predicate-bearing
  `Count(...)` for lists and dictionaries, and list `IndexOf(value)` with the
  same value/reference equality semantics as `Contains`.

### Changed

- **Breaking:** the project export schema version is now 26 and the supported
  NeoScript compiler revision is now 13. Predicate `count` and `indexOf` IR are
  rejected at the version/revision gates by older or stale runtimes.

## [0.26.0] - 2026-08-19

### Added

- Deserialize and lazily evaluate compiler-revision-12 `conditional` pointers
  emitted for NeoScript `condition ? whenTrue : whenFalse` expressions.
- Deserialize and evaluate revision-12 `delegateClosure` pointers, preserving
  explicit by-value captures when a returned NeoDelegate is stored or
  serialized.
- Dynamically dispatch generic `Equals(other)` calls to a runtime Class's
  compatible Function/NSFunction override, with ordinary value equality as the
  fallback when the Class has no such member.
- Evaluate the P71 `List.Repeat(value, count)` builtin: `listRepeat` intrinsic
  IR nodes evaluate the value once and the count once, then produce `count`
  entries of that single value — the same reference repeated for
  reference-typed entries — charging `count` to the shared collection-entry
  budget before allocating, with cross-runtime parity-fixture coverage.

### Changed

- **Breaking:** the project export schema version is now 25 and the supported
  NeoScript compiler revision is now 12. Conditional and captured-closure
  pointers and generic-Equals fallbacks stamped with an older revision are
  rejected before execution, the unselected conditional result pointer is
  never evaluated, and a compiled body may carry a `listRepeat` node an older
  runtime has no converter arm for, so exports must be regenerated from a
  matching web release.

### Fixed

- Accept compiler-revision-12 lambda parameter ids when validating stored
  NeoDelegate closure defaults during project load. Delegate invocation is
  positional, so closure-unique ids no longer prevent a valid schema-24 export
  from loading.
- Stop synchronization progress updates from forcing an Editor-window repaint
  for every file step. The initial and terminal states still repaint, while
  intermediate messages remain available on the next natural repaint.
- Stop synchronization from running two project-wide asset database refreshes
  after its outputs have already been imported directly. This avoids redundant
  full-project scans and the associated editor/GPU work under memory pressure.

## [0.25.0] - 2026-08-18

### Added

- Evaluate the P69 `Math` builtin namespace: `mathOp` intrinsic IR nodes
  (`Min`, `Max`, `Clamp`, `Round`, `Floor`, `Ceiling`, `Truncate`, `Abs`,
  `Sign`, `Sqrt`) dispatch through `System.Math` on the float path and
  `NeoDecimalMath` on the decimal path, with round-half-even midpoints and
  cross-runtime parity-fixture coverage.

### Changed

- **Breaking:** the project export schema version is now 23. Exports must be
  regenerated from a matching web release, since a compiled body may now carry
  a `mathOp` node an older runtime has no converter arm for.

## [0.24.4] - 2026-08-18

### Fixed

- Reject object spawns when any authored `PlacementTiles` cell overlaps an
  existing object footprint on the same layer, including non-origin overlaps
  for both value-backed and class-default objects.

## [0.24.3] - 2026-08-18

### Fixed

- Resolve placed-object occupancy from authored `PlacementTiles` instead of
  expanding the visual `Size` rectangle. Empty or invalid placement maps occupy
  only the origin cell, matching the world editor while allowing irregular
  footprints and tall sprites that do not block their full visual span.

## [0.24.2] - 2026-08-14

### Added

- Load and validate collection-bound lookup variant folders and row-bound
  Variant pointers from schema-22 exports.
- Resolve `NeoLookupVariant<TObject, TValue>` handles and generated lookup
  trees, carrying the selected collection row through `Initialize`,
  `ToVariant`, NeoScript evaluation, and Variant member reads and writes.

### Changed

- **Breaking:** the project export schema version is now 22 and the supported
  NeoScript compiler revision is now 11. Exports must be regenerated from a
  matching web release so lookup-folder bindings and row pointers cannot be
  silently ignored by an older runtime.

## [0.24.1] - 2026-08-14

### Fixed

- Stop explicitly null Class values from materializing child declarations,
  which could incorrectly evaluate computed child defaults as literals.

## [0.24.0] - 2026-08-13

### Added

- P67 NeoObject variants: NeoScript compiler revision 10 — the `variant`
  pointer and the `variantInitialize` / `variantApply` intrinsics — executes on
  device, so one variant's `initialize` may delegate to another's `Initialize()`
  and `source.ToVariant(...)` applies in place from authored NeoScript.
- P67 NeoObject variants: deserialize the new `variants` export collection and
  resolve a `NeoVariant<T>` handle from it, so generated `Class.Variants`
  static trees construct through a variant (`Initialize()`) and apply one in
  place (`ToVariant`). A variant's `Overrides` and `ChildOverrides` are null
  when unauthored, which means empty everywhere they are read.

### Fixed

- Variant members are now readable and writable on device: the writable node
  factory, the value factory, and the declaration-default factory all gained
  the missing arms, so a class declaring a `NeoVariant<T>` member materializes
  instead of throwing, its setter writes, and an authored default survives.
- NeoScript reads of a variant member now yield the stored `{classId,
  variantId}` pair instead of null, matching the web evaluator.
- `Class.Variants.X.Initialize()` now resolves the generated factory it needs,
  instead of throwing for every generated type.
- A variant reached through both a base-typed member and its own class's
  `Variants` tree no longer throws on the second resolution.
- Applying a variant no longer releases the receiver's compiled animation
  clips or stops its running animations: variant application writes members,
  it does not end the object's life.

### Changed

- **Breaking:** the project export schema version is now 21. Exports must be
  regenerated from a web app of the same release; the SDK enforces exact
  equality, so an older runtime cannot load an export whose `Variants` lookups
  it would silently resolve to the bare class.

## [0.23.1] - 2026-08-13

### Fixed

- Materialize list and dictionary payloads before applying NeoScript call-site
  initializer blocks, so their entries can contain constructed Class values.
  The call-site path now reuses the same recursive constructor payload factory
  as generated C# construction.

## [0.23.0] - 2026-08-13

### Added

- P66 sealed classes: deserialize the class-level `isSealed` export field and
  emit `sealed partial class` for matching generated C# types, preserving the
  project inheritance contract for game code.

### Changed

- **Breaking:** the project export schema version is now 20. Exports must be
  regenerated from a web app of the same release; the SDK enforces exact
  equality so older runtimes cannot silently treat sealed types as extensible.

## [0.22.1] - 2026-08-12

### Fixed

- Refuse a full synchronization whose generated C# payload is empty before
  replacing any existing project files, preserving the last usable generated
  types when server-side code generation fails.
- Fall back to a full export when the cached project is missing a non-empty
  `NeoGeneratedTypes.cs`, instead of reporting that the project is already
  synchronized.

## [0.22.0] - 2026-08-12

### Added

- Deserialize and evaluate the optional `withProvenance` field on NeoScript
  reference pointers. A true flag selects the nearest receiver-scoped clone
  whose `sourceValueId` matches the authored id; absent or false continues to
  resolve the exact row id. Equal-distance clone matches fail as ambiguous.

### Changed

- **Breaking:** the project export schema version is now 19 and the supported
  NeoScript compiler revision is now 9. This prevents older SDKs from silently
  ignoring provenance on animation selectors and targeting shared authored
  children.
## [0.21.0] - 2026-08-12

### Added

- Accept parameter default values (P65) on every `argumentTypes` surface:
  `FunctionArgumentTypeInfo.defaultValue` is a one-key wrapper whose payload
  the parameter's own kind interprets. Absence is the only spelling of "no
  default", so a wrapper carrying `value: null` is an explicit null default
  and a bare `defaultValue: null` on the wire is rejected as malformed.
- Fill omitted arguments callee-side from the callee's current
  `ArgumentTypes`, mirroring the web evaluator: NSFunction invocation, both
  native-dispatch evaluator paths, declared constructors, and base clauses
  accept a trailing-omission arity range whose minimum is the non-defaulted
  parameter count. Enum defaults materialize from the stored option id,
  decimals keep their canonical string, and an explicit null default fills
  `null`. Closure and delegate arity stay exact (P60).
- Resolve declared and base constructor calls by argument-name subset with
  C#'s betterness tie-break — the candidate filling in the fewest defaults
  wins, a tie reports the existing ambiguity error, and a constructor whose
  every parameter is defaulted is parameterless-callable. Missing arguments
  for non-defaulted parameters keep their previous error text.
- Read the P53 agent-rig manifest (`rig.json`, `formatVersion` 1) in the editor,
  selected by `NEO_COMPOSE_RIG_MANIFEST` or a `.neo-rig` pointer walked up from
  the Unity project. The reader rejects an unsupported format version, a
  manifest missing `rigId` / `deployment.name` / `web.origin`, any
  secret-looking field name, and environment/pointer disagreement.
- Apply the active rig manifest as an editor-only effective-configuration
  overlay: the committed `NeoComposeConfig` is cloned with `HideFlags.DontSave`,
  endpoints (and, for a seeded rig, project identity) come from the manifest,
  the developer-owned `runtimeOAuthOverridden` latch is honoured, and saving the
  clone is a logged no-op. `NeoComposeConfig.LoadDefault` resolves the overlay
  under `UNITY_EDITOR` only; player builds keep the committed release config.
- `NeoComposeBatchSync.Run` — a headless synchronize entry point for
  `-batchmode -executeMethod`, backed by
  `NeoComposeNonInteractiveConfirmationService` so no dialog can open.

### Changed

- **Breaking:** the project export schema version is now 18. Exports must be
  regenerated from a web app of the same release; the SDK enforces exact
  equality. An SDK that predates P65 would read a defaulted parameter as
  plain-mandatory and throw arity errors at evaluation instead of filling the
  default, which is what the gate exists to prevent.
- Register every effective positional signature of a defaulted constructor in
  the duplicate-overload guard, matching the declaration-time distinctness
  check the web compiler applies.

## [0.20.4] - 2026-08-10

### Changed

- Prepare NeoScript collection callback validation, return contracts, and
  parameter binding plans once per operator. Callback invocation now retains
  its parameter slots while still clearing body-local state (P58).
- Make animation-sized NeoScript Class construction incremental by reusing
  validated ownership edges, cached runtime Class plans, atomic Session graph
  publication, and lightweight row-backed evaluation results. The 259-Class,
  1,166-row PlayMode fixture now measures 8.067ms median, down from 1,325.913ms.

## [0.20.3] - 2026-08-10

### Changed

- Pre-size NeoScript `Where` and `Select` result builders from the source
  collection count, capped by the remaining P54 produced-entry budget, to
  reduce backing-store growth and copying without weakening resource limits
  (P59).

## [0.20.2] - 2026-08-09

### Changed

- Replace copied NeoScript callback scopes with parent-linked frames so callback setup scales with parameter count instead of captured caller bindings, while preserving lexical isolation and read-only diagnostics (P56).

## [0.20.1] - 2026-08-09

### Changed

- Stop `First`, `FirstOrDefault`, and collection `Contains` scans as soon as their result is known. Terminal scans resolve and charge only visited entries while preserving list/dictionary order and stored value-reference identity (P55).

### Fixed

- The first Save/Session write shadowing an authored NSDelegate row now
  clones the row (persisted-copying its payload) instead of throwing
  `Unsupported save value row type 'DelegateMemberValue'`.
- Shadowing a P42 `$partial` structured-leaf row into a Save/Session
  overlay now clones the row (deep-copying its envelope) instead of
  throwing `Unsupported save value row type 'PartialLeafMemberValue'`.

## [0.20.0] - 2026-08-07

### Added

- **NSAction multicast members (P62).** `MemberKind.NSAction` (ordinal 26)
  declares a void member holding an insertion-ordered set of member-target
  listeners. Invoking one fires every listener in stored order; an empty set
  is a successful no-op.
- `NeoAction` and `NeoAction<P1>` … `NeoAction<P1, …, P16>` registry classes
  with `AddListener` / `RemoveListener` (over `System.Action<…>` and
  `NeoDelegateValue`), `Invoke`, a read-only `Listeners` list, and
  `operator +` / `operator -` that perform the durable write and return the
  same instance. Subscriptions are ordinary member-value writes, deduplicated
  by `(memberId, valueId)` identity.
- `NeoMemberAction` member nodes with `Bind()` … `Bind<P1, …, P16>()`
  returning a reference-stable `NeoAction` per member node. A C# `Invoke`
  runs the same fan-out a NeoScript call runs: it supplies the owning row as
  the receiver for null-`valueId` listeners, and a throwing listener stops
  the invocation with `{action}[{owningRowId ?? "default"}] listener {index}
  threw: …`. Control faults (budget, deferred Function, native-unavailable)
  propagate as themselves rather than as listener errors.
- `NeoGeneratedTypesSupport.RequireSameAction(object? value,
  NeoActionBase expected, string memberLabel)` — the generated setter's
  identity check, which is pure reference identity against the action the
  member's own getter returns; `memberLabel` is error text only.
- `NeoGeneratedTypesSupport.ListenerTargetOf(Delegate listener,
  string? ownerValueId = null)`, plus the `[NeoMemberMethod]` attribute <!-- neo-terminology-audit: allow-line legacy-attribute-domain-word -- names the C# [NeoMemberMethod] attribute, not a Neo domain concept -->
  generated code uses to resolve a method group back to its declaring
  member. A listener whose receiver is the row that owns the action is
  stored with a null `valueId` — byte-identical to the identity NeoScript's
  `this.OnX += this.Handler` lowers to — so subscriptions, deduplication and
  removal are interchangeable across the two languages.
- `NeoActionValue` wire value (`{ listeners: [{ memberId, valueId }] }`), the
  `callAction` IR pointer, and the `addActionListener` /
  `removeActionListener` IR instructions (compiler revision 8).

### Changed

- **Breaking:** the project export schema version is now 17. Exports must be
  regenerated from a web app of the same release; the SDK enforces exact
  equality.

## [0.19.2] - 2026-08-07

### Fixed

- Trusted read-only projection no longer tries to materialize initializer-backed
  aggregate defaults as literal value rows before constructor evaluation.

## [0.19.1] - 2026-08-05

### Changed

- NeoScript constructor evaluation now budgets each materialized Session row
  and collection entry once when nested constructor graphs are republished by
  their ancestors.
- The default constructed-Session-row ceiling is 4,096, matching the web
  evaluator and supporting large authored preview graphs.

## [0.19.0] - 2026-08-03

### Added

- `NeoGeneratedTypesSupport.ReadRequiredSprite` preserves the distinction
  between the canonical non-null `SpriteInfo.Empty` value and a missing or
  unresolved required sprite asset.

### Changed

- Required sprite wrappers and generic bindings project `SpriteInfo.Empty` to
  no Unity `Sprite` without throwing. Non-empty unresolved required assets
  continue to fail closed.

## [0.18.0] - 2026-08-02

### Added

- **Initializer materialization (P61).** Materialized instance rows now
  preserve their evaluated `constructorArgs` creation data while the runtime
  continues to read the stored `value` graph as authority.

### Changed

- Row-level `init` is documented and validated as a declaration-graph shape;
  an exported instance carries `value`, its concrete `classId`, and optional
  `constructorArgs` instead of executable initializer code.

## [0.17.0] - 2026-08-02

### Added

- **First-class NeoScript delegates (P60).** The SDK now mirrors the
  `NSDelegate` wire member and callable type-info shapes, ships
  `NeoDelegate<TReturn, ...>` variants through 16 parameters, and exposes
  typed binding support through `NeoMemberDelegate`.
- Compiled `callDelegate` pointers execute inline closures with lexical
  `this`/`root` capture or dispatch bound native, NeoScript, and nested
  delegate member targets with cycle diagnostics.
- Animation tracks and child overrides resolve `Selector` delegates with the
  authored `OnLoad` or `PerFrame` refresh policy.

### Changed

- NeoScript compiler revision 7 is now supported for first-class delegate
  invocation IR. Older compiled bodies continue to run unchanged.

## [0.16.0] - 2026-07-31

### Added

- **NeoScript `for` and `foreach` loops (P50).** Compiled scripts can run
  C#-style `for` loops and `foreach (T item in Items)` loops, including
  `break` and `continue`. Collection membership is snapshotted at loop
  entry while values are read live, and every iteration participates in
  the evaluator's shared execution budget and resumable state machine.

- **NeoScript `switch` statements (P51).** Typed constant cases, nullable
  selectors, `default`, and switch-local `break` now execute with C#-style
  first-match semantics and no implicit fallthrough. Nested loops and
  switches route `break` to the nearest enclosing construct.

- **NeoScript `try`/`catch` blocks (P52).** Runtime failures can be handled
  as string messages by ordered `catch (string message)` clauses with
  optional `when` filters. An unmatched failure keeps propagating, while
  cancellation, execution-budget exhaustion, and malformed compiled IR
  remain non-catchable evaluator failures.

### Changed

- NeoScript compiler revision 6 is now supported. Revision 4 introduces
  loops, revision 5 introduces switches, and revision 6 introduces
  `try`/`catch`; older compiled bodies continue to run unchanged.

## [0.15.0] - 2026-07-31

### Added

- **Required constructors (P49 §1).** A class may declare its parameter
  list on the class header rather than as a member, and that list then
  becomes the class's only way in. `NeoSchemaClass.requiredConstructorId`
  carries the derived id on the wire. It is held apart from
  `constructorIds` because the two are mutually exclusive — a class that
  declares a required constructor declares no member constructors beside
  it — and because the required constructor is reached through that field
  alone, never through the ordered list.

  Load-time validation collects a class's ownership from both fields, so
  the required constructor's record is no longer swept up as disowned. It
  rejects an export whose class names a missing record, names a record
  another class owns, or declares a required constructor alongside member
  constructors.

  Base resolution consults both fields as well. A subclass of a class that
  declares a required constructor can now reach it — implicitly when the
  base takes no arguments, or by name from a base clause — where before the
  base looked as though it declared no constructors at all.

- **Base-clause initializer blocks (P49 §1.5).** A base clause may settle
  the base's members directly, `: Foo { Bar = bar }`, with or without
  arguments beside it; either half alone is a base clause, so this is the
  shape a base that declares no constructor is reached through.
  `ConstructorRecord.baseInitializerFields` carries the authored entries
  and `compiledBaseInitializerFields` the compiled getters at matching
  positions, evaluated in the declaring constructor's parameter scope.

  The block lands between the base chain and the declaring constructor's
  own body, so construction now runs: member initializers, then each base
  link followed by that link's base-clause block, then this constructor's
  body, then the call-site initializer block — which still wins. Where a
  base clause and a call site settle the same inherited member, the call
  site takes precedence: it is the one visible from where the author is
  standing. Every key in the block must name a stored member of the class
  under construction, and a stale key fails before any expression runs.

- **An `EvaluateDeclaredConstructor` overload that carries call-site
  values.** A generated constructor whose class has members its declared
  parameters do not cover appends those members as optional parameters and
  forwards them in a fifth argument:

  ```csharp
  public Enemy(int Health, NeoString? Name = null)
      : this(
          client,
          NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
              client,
              "class-enemy",
              "ctor-enemy",
              new global::NeoCompose.Runtime.NeoDeclaredConstructorArgument[]
              {
                  new global::NeoCompose.Runtime.NeoDeclaredConstructorArgument(
                      "Health", Health),
              },
              new global::NeoCompose.Runtime.NeoGeneratedConstructorValue[]
              {
                  new global::NeoCompose.Runtime.NeoGeneratedConstructorValue(
                      "Name", "member-enemy-name", Name),
              }),
          false,
          NeoValueOwnership.Session)
  {
  }
  ```

  The four-argument form is unchanged and delegates to the new one, so
  generated code that predates this release keeps compiling. The supplied
  values arrive as the call-site initializer block — step 4 — so a member
  supplied here refines whatever the member initializers and the
  constructor body wrote.

  The appended parameters accept the same value kinds the generated
  member-wise factory accepts, because the two now share one computation
  and cannot drift on what a generated value means: an enum member
  marshals to its option ids, and a List or Dictionary member expands into
  entry rows stamped with the class's generic bindings rather than being
  written verbatim. A Class value nested inside a supplied collection is
  adopted through the ordinary import funnel, so a parentless Session row
  attaches as-is, an already-parented row is rejected by name, and a Save
  or Asset row is cloned — the same rules a Class member assigned at the
  call site follows. A `null` for an appended optional parameter means
  *omitted*: the member keeps its initializer and its default, matching the
  generated `= null` and matching `CreateWritableClassValue`. That is the
  opposite of a `null` written in a NeoScript initializer block, which
  clears the member.

### Changed

- **A class that declares a required constructor cannot be constructed any
  other way (P49 §1.3).** The three paths that settle members without
  invoking a constructor now fail closed rather than publishing a
  half-settled instance: the implicit parameterless `new`, the generated
  member-wise factory, and the schema-derived `classConstructor` intrinsic
  that backs a `Foo { … }` construction expression in NeoScript. The error
  names the required constructor's parameters in declaration order.
  Settling a member is not the same as satisfying the constructor, and the
  header's parameter list is the statement that those values are not
  optional.

  The compiler rejects all three call sites too, so reaching one of these
  errors at runtime means stale generated code or stale compiled IR.
  Re-export the project and regenerate `NeoGeneratedTypes.cs`.

### Fixed

- A constructor record whose authored `code` is absent now loads.
  `ConstructorRecord.code` is nullable, and the absence is meaningful: a
  required constructor that declares no `init` block at all stores no
  source, which is indistinguishable at runtime from a block that was
  declared and left empty. The SDK executes the compiled `action` and never
  the source, so a truncated export is still caught — by the missing
  action rather than by the missing text.

## [0.14.0] - 2026-07-30

### Breaking

- **`NeoPlayDirection` is a wrapper class rather than a C# enum, and
  `Backward` is now `Reverse`.** A track row carries its direction as
  authored data, so the direction a play call takes and the direction a
  track stores have to be the same type. The direction enum's option ids are
  contract ids — identical in every project — so the SDK ships that
  option-id wrapper once instead of every project generating an equivalent
  type beside it:

  ```csharp
  // before
  clip.PlayLoop(NeoPlayMode.Repeat, NeoPlayDirection.Backward);

  // after
  clip.PlayLoop(NeoPlayMode.Repeat, NeoPlayDirection.Reverse);
  track.Direction = NeoPlayDirection.Reverse;   // the same type
  ```

  The play methods' `direction` parameters now default to `null` and
  coalesce to `Forward`, because a class instance is not a compile-time
  constant; `PlayOnce()` and `PlayOnce(NeoPlayDirection.Reverse)` are
  unaffected. `NeoPlayDirectionIds` is retired — the wrapper carries its own
  ids, alongside `IsKnown` and `FromOptionId`.

  Two behaviors worth knowing: `FromOptionId` interns an unknown id rather
  than throwing, because strictness belongs in load validation; and `Text`
  without a `NeoClient` returns the raw text id, because the SDK cannot
  reach a project's localization singleton the way generated code can.

- **`NeoSpriteMaskInteractionIds` is replaced by a shipped
  `NeoSpriteMaskInteraction`.** This enum gets the same treatment for the
  same reason — it is the other enum the SDK's own API speaks, through
  `INeoSpriteObjectValue.MaskInteraction` and the renderer — so the two are
  one pattern rather than two. The Unity mapping moves to
  `NeoSpriteMaskInteractions.ToUnity`, which takes an option id directly:

  ```csharp
  // before
  renderer.maskInteraction =
      NeoSpriteMaskInteractionIds.Parse(spriteObject.MaskInteraction);

  // after
  renderer.maskInteraction =
      NeoSpriteMaskInteractions.ToUnity(spriteObject.MaskInteraction);
  ```

  It sits beside the type rather than on it because the wrapper's body has
  to stay byte-identical to what codegen would emit. `MaskInteraction` on
  the value contract stays a `string` option id — that contract is the
  renderer's data view, and generated code bridges to it from its own typed
  member.

  The four smart-tile enums keep being generated per project. They are
  authored data no SDK API mentions, so nothing forces them to be one shared
  type.

- **A child track that runs past its parent clip is truncated rather than
  rejected, and an exhausted window stops writing.** The fit rule that
  failed such a clip at load is gone, and so is the clamp-and-hold that kept
  writing a child's last frame after its window ended. Content that leaned
  on either behavior renders differently. Two validations replace the fit
  rule: `StartFrame` at or past the clip's `Duration`, and an empty or
  inverted crop window.

### Added

- **Animation segments (P48 §1).** A segment is a frame-indexed sequence of
  one member's values — the value-lane counterpart to a clip. Frames are
  sparse and hold until the next authored row or the end of `Duration`, and
  a segment carries no fps of its own: the clip that schedules it owns the
  clock.

- **Segment tracks (P48 §2, §4).** A segment track writes one member of one
  child, one value per applied frame, where a child track hands off to
  another clip. The member it writes is the one its class names with
  `@settings(target:)`, resolved through the class chain, so a project's own
  subclass inherits the target rather than restating it. Both track kinds
  append into one per-frame action stream in `Tracks` order, which is what
  makes last-write-wins the execution order.

  A track resolves its `Segment` **every applied frame** — as a stored
  value, a lookup dereference, or a getter — so a change made mid-playback
  shows on the next frame. Equipping a different asset mid-animation
  re-resolves; a Session-stored `Duration` written at runtime changes the
  window on the next frame.

- **Scheduled playback on every track (P48 §2.1).** Tracks carry
  `Direction` and a crop window (`OffsetStartIndex`, `OffsetEndIndex`), so
  embedding a child clip reversed or cropped is authored composition rather
  than something a call site has to know. Crop applies in the content's own
  frame space before fps scaling, and `Reverse` maps `t → (D−1)−t` across
  the whole resolved timeline, so nested content follows.

- `NeoSchemaClass.targetMemberId` on the wire DTO, mirroring the schema's
  class-level write target.

- `NeoAnimationDefinition` now implements `IDisposable`.

### Fixed

- A sprite written by a clip or a segment now re-renders. `SpriteRenderer`'s
  sprite was assigned only at spawn, so sprite-family writes (`Sprite`,
  `FlipX`, `FlipY`, `MaskInteraction`) updated the data model and never the
  rendered object. `SortingOrder` remains spawn-only — its rendered value
  composes with spawn-time layout state.

## [0.13.1] - 2026-07-29

### Fixed

- Editor device authorization now keeps polling through connection failures,
  HTTP 429 responses, and transient 5xx responses until the device-code
  deadline. `Retry-After` is honored, while permanent OAuth errors still end
  the attempt immediately.
- Editor sign-in now verifies that a freshly constructed token store can read
  the persisted credential before reporting success, and logs the final flow
  outcome without logging access tokens or device codes.
- Linux Secret Service storage now uses a resilient native-plus-file backend:
  failed native operations fall back safely, reads probe both stores, fallback
  credentials migrate back when Secret Service recovers, and sign-out clears
  both stores. The fallback warning is emitted once per editor session.
- Restricted file credentials now require an absolute path outside the Unity
  project, use atomic writes, enforce checked directory/file permissions, and
  verify the stored value after writing.
- The Hello World sample now tracks its Unity package manifest and lockfile,
  and its Spanish localization fixture once again covers the generated Planet
  text used by the downstream test suite.

## [0.13.0] - 2026-07-28

### Breaking

- **Project export schema version 14 → 15.** The runtime accepts only 15, so
  a `project.json` exported before this release fails to load with a message
  telling you to re-export. Re-export the project and regenerate
  `NeoGeneratedTypes.cs` after upgrading. The bump carries two new payloads
  the runtime must have in order to construct instances correctly:
  member/row `init` bodies and the `constructors` collection.

  The compiled-IR gate moves with it: `compilerRevision` 2 → 3. IR compiled
  at revision 3 does not run on 0.11.0, and this release still runs
  revisions 1 and 2.

### Added

- **NeoScript initializers (P43 §1).** A member's stored default — and a
  stored value row — may now carry an `init` instead of a literal `value`:
  authored NeoScript source plus server-compiled IR. `init` is a *member
  initializer* in the ordinary sense, so the SDK **evaluates it every time an
  instance is constructed** rather than reading a value baked at the last
  push. A runtime-constructed instance therefore reflects live state, which
  is the whole point of storing the initializer rather than its output.

  Two consequences worth knowing:

  - An `init` on an **optional** member now materializes at construction.
    `CreateWritableClassValue` previously filled defaults only for required
    members; an initializer is an explicit statement that the member has a
    value, so it is no longer subject to that filter.
  - A value container carries either `value` or `init`, never both. The JSON
    readers reject a container carrying both rather than silently preferring
    one.

- **Declared class constructors (P43 §6, §8).** A class may declare
  constructors with named, non-stored parameters and a NeoScript body.
  Codegen emits one C# constructor per overload, backed by
  `NeoGeneratedTypesSupport.EvaluateDeclaredConstructor` and the new public
  `NeoDeclaredConstructorArgument`:

  ```csharp
  public EyePart(bool IsRight)
      : this(
          client,
          NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
              client,
              "class-eye-part",
              "ctor-eye-part",
              new global::NeoCompose.Runtime.NeoDeclaredConstructorArgument[]
              {
                  new global::NeoCompose.Runtime.NeoDeclaredConstructorArgument(
                      "IsRight", IsRight),
              }),
          false,
          NeoValueOwnership.Session)
  {
  }
  ```

  Construction runs the four steps in order, matching mainstream OO
  languages: member initializers, the base constructor chain, this
  constructor's body against `this`, then the call-site initializer block —
  which wins. An overridden member's initializer still **runs** and is then
  overwritten, which is observably different from never running it when the
  initializer throws.

  Classes that declare no constructor keep their member-wise factory
  constructor unchanged.

- **Construction depth cap.** Nested construction is bounded at 64 — the same
  limit as the NSFunction call depth — with a diagnostic naming the class
  chain. It is counted separately from the NSFunction call stack because
  construction recurses through member initializers and base constructors
  rather than through calls.

- **Constructor record validation at load.** A class's `constructorIds` and a
  constructor's own `classId` are checked in both directions, so neither a
  dangling id nor a disowned record can load. Bodies are checked for the
  `__this__, __root__, __arg_N__` envelope and a void return, and overloads
  that would generate two identical C# constructors are rejected by name.

## [0.12.0] - 2026-07-28

### Changed

- The "legacy pre-0.7 placement" throw in animation child resolution now fires
  only when **not one** `Children` row on the node carries `sourceValueId`
  provenance. Until now a single unstamped row was taken as proof the whole
  placement predated provenance, and any clip reference that did not match on
  that node threw instead of taking 0.10.0's warn-and-skip path.

  Mixed nodes — some rows stamped, some not — are a normal steady state as of
  P44. Rows written by an explicit assignment in Neo source are authored
  content and deliberately carry no stamp, and the authored-provenance backfill
  deliberately leaves rows it cannot structurally correspond to a class default
  unstamped. On such a node an absent slot is an absent slot, so it now skips
  with the usual single deduped warning rather than failing the clip with a
  migration message that would not be true. A node where **every** row is
  unstamped is still genuinely un-migrated data and still throws, with the
  message reworded to "none of its Children rows carry ...". Ambiguity — one
  node carrying two rows with the same stamp — is unchanged and still throws.

### Added

- Nested class rows authored on the web or pushed by the CLI now carry
  `sourceValueId` provenance pointing at the class-default row they were
  materialized from, so a clip declared on a class finally resolves its
  `ChildOverrides` and `Tracks` when that class is used as a `Children` row, at
  any depth. No runtime change was needed for this: `ResolvePlacedChild`
  already matched stamps scoped to one node's `Children`, `CompileChildTracks`
  already recursed into the resolved row's own graph, and the placement clone
  already forwarded `source.sourceValueId ?? source.id`. The stamps are what
  was missing. Sibling rows materialized from one class default carry identical
  child stamps and animate independently, because resolution never leaves the
  node it was asked about.

## [0.11.0] - 2026-07-28

### Breaking

- Generated Sprite properties change type. `public virtual Sprite Portrait`
  becomes `public virtual NeoSprite Portrait`, the optional form becomes
  `NeoSprite?`, the read-only interface member becomes `NeoReadOnlySprite`,
  and the fields token becomes `NeoField<NeoSprite>` /
  `NeoField<NeoSprite?>`. Regenerate `NeoGeneratedTypes.cs` after upgrading;
  a file generated before P42 does not compile against this version, and this
  version's generated file does not compile against 0.10.0.

  Sprite joins the wrapper family `NeoVector2/3(Int)` and `NeoColor` already
  belong to, and the same source-compat rules apply. `Sprite s =
  obj.Portrait;` still compiles through the implicit
  `NeoReadOnlySprite → UnityEngine.Sprite` operator, but `var s =
  obj.Portrait;` now infers `NeoSprite`, and any overload resolved on the
  property's static type can shift. Constructor parameters are deliberately
  **unchanged** and still take `Sprite` / `Sprite?`, matching Color's
  precedent.

  Note that the "required member has no synchronized asset" throw moved off
  the generated getter and onto `Resolve()` and the implicit conversion. The
  message is byte-identical, so `catch`/assert text still matches, but it now
  fires when you resolve rather than when you read — which is the point:
  `obj.Portrait.SliceIndex` no longer throws for an asset that has not been
  synchronized into Unity.

- **Optional sprites need `?.` before `Resolve()`.** User-defined implicit
  conversions do not lift for reference types, so on an optional member
  `Sprite s = obj.Badge;` compiles and then throws a
  `NullReferenceException` at runtime whenever `Badge` has no value — the
  compiler applies the operator to a null `NeoSprite`. Write
  `obj.Badge?.Resolve()` instead. This hazard is new for sprites: before P42
  `obj.Badge` was already `Sprite?`, and the assignment simply would not
  compile. Required sprites are unaffected — the property is non-nullable.

  Every wrapper is a reference type, so the shape is the same on `NeoColor?`
  and the optional `NeoVector*` properties; it is called out here because
  sprites are the ones whose property type just changed under existing code.
  In a `#nullable enable` file the compiler flags the conversion argument
  (CS8604), but that is a warning, and code compiled without nullable context
  gets no diagnostic at all.

- **`obj.Sprite == someUnitySprite` no longer compiles.** The sprite wrapper
  pair deliberately declares only wrapper/wrapper `==` and `!=`. It has no
  mixed wrapper/native overloads, because `UnityEngine.Sprite` is a reference
  type and such an overload would make the far more common `wrapper == null`
  ambiguous. Compare with `obj.Sprite.Resolve() == someUnitySprite`, or
  compare addressable values with
  `obj.Sprite == new NeoSprite(fileId, sliceIndex)`. `NeoVector*` and
  `NeoColor` keep their mixed overloads — their native types are structs, so
  the ambiguity does not arise.

- The project export schema version moves from 13 to 14. `NeoClient` requires
  an exact match with no negotiation, so the web app and this SDK ship
  together: an export produced before P42 is rejected with a clear message,
  and a P42 export is rejected by 0.10.0.

- **This overturns `specs/color-member.md` §6, decisions 5-6.** That decision
  made every structured-leaf wrapper get-only on purpose, and
  `NeoVectorWrapperRetrofitTests` existed specifically to lock the rule in.
  P42 reverses it deliberately, so those tests were rewritten to the new
  contract rather than deleted — the file still guards the boundary, it now
  guards a different one (write-through where the wrapper is bound, local
  mutation where it is detached, and a runtime throw on a read-only instance).

### Added

- Addressable fields on structured leaf members. A sprite's `FileId` and
  `SliceIndex`, a vector's `x`/`y`/`z`, and a color's `r`/`g`/`b`/`a` are now
  readable, writable, and individually addressable.

  **The casing difference is deliberate, not an oversight.** Sprite's fields
  are PascalCase — `FileId`, `SliceIndex` — while vector components stay `x`,
  `y`, `z` and color channels stay `r`, `g`, `b`, `a`. Vectors and colors keep
  lowercase so they read the same as the Unity types they project to
  (`UnityEngine.Vector3.x`, `UnityEngine.Color.r`); renaming them would break
  shipped API for nothing. Sprite has no Unity counterpart to match and it
  already had a PascalCase surface in NeoScript, so it takes the one spelling
  its own convention implies. There is exactly one name per field on every
  public surface — C#, NeoScript, and `.neo` source — and no lowercase
  sprite-field alias exists.

  The **stored record keys are unchanged and stay lowercase everywhere**:
  `fileId`, `sliceIndex`, `x`, `y`, `z`, `r`, `g`, `b`, `a`. Nothing on the
  wire moved. `SpriteValue` — the serialization DTO reached through
  `NeoReadOnlySprite.Value` — therefore still has lowercase `fileId` and
  `sliceIndex` fields, and `{"$partial": {...}}` override envelopes still
  carry stored keys.

- Everywhere that accepted a `Sprite` by inspecting its type now also accepts
  a `NeoSprite`: tile sprite discovery, NeoScript function arguments and their
  validation, and native function arguments. This matters because the implicit
  conversion that keeps compiled call sites working is a *user-defined*
  operator — invisible to `IsAssignableFrom` and to a `value is Sprite`
  pattern — so a consumer that matched on the type rather than taking one as a
  parameter silently stopped seeing sprites when the generated property type
  moved. It cost the tile renderer its sprites with no error of any kind.
  Passing `obj.Portrait` to an NS or native function works as before.

- `NeoReadOnlySprite` / `NeoSprite`, the wrapper pair Sprite never had.
  `NeoReadOnlySprite` exposes `FileId`, `SliceIndex`, `Value`, and
  `Resolve()`; `NeoSprite` adds settable `FileId` / `SliceIndex` and the
  implicit `UnityEngine.Sprite → NeoSprite` conversion so
  `obj.Portrait = someUnitySprite;` still reads the same. The
  `NeoReadOnlySprite → UnityEngine.Sprite` operator is declared on the
  read-only base, so read-only consumers convert too.

- Write-through setters on every writable wrapper — `NeoVector2`,
  `NeoVector2Int`, `NeoVector3`, `NeoVector3Int`, `NeoColor`, `NeoSprite`.
  Binding decides what a field write means. A **bound** wrapper is the one a
  generated getter hands you: `obj.Position.y = 1f` reads the leaf's current
  value, patches the one field, and writes the whole leaf straight back. A
  **detached** wrapper — the implicit operator, `new NeoVector3(...)`, a
  factory argument — is a value copy, and mutating it stays local until it is
  assigned. Whole-value assignment is still a copy in both cases, so
  `a.Position = b.Position` does not link the two members.

  Writing a field on a wrapper obtained from a read-only generated instance
  throws at runtime rather than failing to compile: a read-only instance still
  hands out a wrapper over a writable node, so the guard cannot live in the
  type system. Color channels reject values outside `[0, 1]` rather than
  clamping them, matching what the JSON converter has always done on the read
  path.

- `r`, `g`, `b`, and `a` on `NeoReadOnlyColor`, which previously exposed only
  `Value`. New surface, not a shadow of an inherited member.

- Field-level animation overrides. A frame can override `Sprite.SliceIndex`
  alone and leave `FileId` as whatever the object currently holds — authored
  as a default, written at runtime by game code, or synced live. One authored
  clip then drives every art variant that shares a slice layout, instead of
  needing one copy of the clip per sheet. The same applies to a single vector
  component or color channel, so a frame can animate `Position.y` while
  something else owns `Position.x`.

  A partial structured leaf travels as an explicit `{"$partial": {...}}`
  envelope and is legal only inside an animation override graph; anywhere else
  it is rejected by name.

- `NeoGeneratedTypesSupport.SpriteValue` overloads taking
  `NeoReadOnlySprite?`, which generated sprite setters now bind to. They read
  the addressable pair off the wrapper directly instead of round-tripping
  through a resolved `UnityEngine.Sprite`, so writing a sprite whose file is
  not synchronized into Unity neither throws nor silently loses its slice
  index. The wrong-sheet template check is preserved and reports identically.

### Fixed

- **An unrecognised `$partial` field could land on the wrong component.** The
  animation composer matched the first key or two of each leaf kind and let
  everything else fall through to the last one, so a field write carrying a
  key the kind does not declare — `z` on a `Vector2`, `q` on a `Color` —
  composed a value nobody authored (`y = 5`, `a = 0`) rather than being
  ignored. Export validation already refuses such a key by name, so this was
  only reachable for a field list that got past it; the composer now drops any
  key the leaf does not carry, matching the web resolver's
  `applyStructuredLeafPartial` rule. The cross-runtime frame fixture gained a
  `partialCompositions` section that pins the composed value, and the
  authorship of an empty `{"$partial": {}}`, on both runtimes.

- **A leaf write notified subscribers twice.** `NeoMemberColorWritable.Set`
  and its siblings for every other leaf kind called `NotifyChanged()` after
  `client.SetWritableValue` — which had already delivered the notification to
  the same node through `OnWritableValueChanged` → `OnValueIdChainChanged`. So
  a handler registered with `OnChanged` ran twice per write. This predates
  P42, but P42 is what makes it visible: `obj.Position.y = 1f` routes through
  the leaf's `Set` while `obj.Position = v` routes through
  `NeoMemberClass.SetSerializedValue`, which deliberately leaves notification
  to the child — so the two spellings of the same write notified a different
  number of times. The redundant call is gone from all fifteen leaf setters;
  the `BindNewValue` path still notifies explicitly, because it publishes the
  row before the node's own resolution chain points at it. If you counted
  notifications from a direct `node.Set(...)` call, the count halves.

- **A `$partial` structured-leaf envelope in a member declaration default is
  rejected instead of silently swallowed.** Decision D10 makes the envelope
  legal only inside an animation override graph, and a declaration default is
  never one — but nothing enforced it here. A stray
  `{"$partial": {"sliceIndex": 1}}` under a Sprite declaration was fed
  straight into `SpriteValue`, came back out with a null `fileId`, and became
  "no value" with no diagnostic anywhere. `MemberConverter` now names the
  member and its kind; `MemberValueBaseConverter` raises the same error for a
  carrier deserialized without member context. The `PartialLeafMemberValueBase`
  carrier — declared so an envelope could "report a precise error" that no
  code ever raised — is gone, since the error is now raised before any carrier
  is built. Whole-value defaults are untouched, and a Dictionary default with
  a `$partial` *string* entry still resolves exactly as before.

- **`NeoSprite.SliceIndex` rejects a negative index** with
  `ArgumentOutOfRangeException` rather than writing it through. NeoScript's
  field-assign path already refused one ("Sprite field 'sliceIndex' must be 0
  or greater") and the animation apply path skips one, so the C# wrapper was
  the only way to store a sprite that no resolver can ever resolve and that
  nothing anywhere reports. The upper bound stays a resolution-time null: how
  many slices a file has is known only to a synchronized asset database.

- **Reading a vector or color leaf with no value no longer claims the member
  is "Required".** `NeoVectorValues.ReadVector*` and `NeoColorValues.ReadColor`
  hardcoded the word regardless of the member, so `obj.Glow.a` on an *optional*
  colour with no row reported "Required Color 'Glow' has no value." — false,
  and pointing at the wrong fix. The message now names the field that was read
  and says nothing about requiredness, matching `NeoSprite`:
  `Cannot read 'a': Color 'Glow' has no value.` A whole-value read
  (`obj.Glow.Value`) has no one field to blame and reports
  `Color 'Glow' has no value.` Required members report exactly the same text —
  one shape per condition. Generated getters for required members are
  unaffected; their own `"Required int 'X' has no value."` is accurate and
  unchanged. This predates P42; assertions matching on the old text need
  updating.

## [0.10.0] - 2026-07-28

### Breaking

- `INeoWorldObjectValue` gains `bool Enabled`. Every generated world object
  implements this interface, so a `NeoGeneratedTypes.cs` generated before P41
  **will not compile** on this version — this is a harder break than P40's,
  which degraded silently. Re-export projects and regenerate their C# types
  after upgrading.
- The project export schema version moves from 12 to 13. `NeoClient` requires
  an exact match, so an export produced before P41 is rejected with a clear
  message rather than loading and drawing objects that should be hidden.

### Added

- Optional object children. `NeoObjectBase` carries an `Enabled` bool
  defaulting to true; when false, the object and its whole subtree are
  deactivated and contribute no collider. The renderer still **builds** the
  subtree rather than skipping or destroying it, so a runtime `Enabled` write
  toggles it straight back on, and a clip playing on or through a disabled
  object keeps running and keeps writing values. Disabling a nested part hides
  its subtree regardless of each child's own value, and re-enabling restores
  exactly what was there.

  This is what an empty equipment slot is made of: author the slot once, hide
  it when nothing is equipped, and never write to `Children` at runtime — so
  the authored graph a clip validates against and the graph the player resolves
  against stay identical.

  `INeoObjectSpawnHooks.OnObjectSpawned` still observes a fully-built, fully
  **active** subtree: the renderer applies visibility to the placed root *and*
  every composition child only after the hook returns, so a
  `GetComponentsInChildren` in a spawn hook sees hidden layers too, without
  passing `includeInactive`.

  The value model is now the single source of truth for visibility, the same
  way it already was for `Position`. Calling `SetActive` directly on a
  renderer-spawned object is reverted the next time that object's own `Enabled`
  changes; write `Enabled` instead. Code that hid renderer-spawned objects by
  hand before P41 — which was the only option, since the renderer never called
  `SetActive` — needs to move to `Enabled`.

  Reconciling is scoped to writes that can carry an `Enabled`, so a placement's
  own `Position`, `Size`, or `Sprite` write — and therefore every frame of a
  clip animating the placement itself — costs no visibility work at all. A
  write that reaches the placement through its `Children` still reconciles, but
  compares one bool per object value rather than round-tripping every
  GameObject: a 400-tile layer-link child is one comparison, not 400.

  One edge stays as it was, and it is worth stating precisely: a composition
  part that renders nothing at all — an empty `Children` list, or a subtree cut
  short by the composition depth limit or a cycle — is still destroyed rather
  than kept, and does **not** count towards its parent's rendered children. The
  consequence to watch is the parent, not the part: an object whose only child
  is such a part falls back to drawing its own root sprite, exactly as if it
  had no composition at all. A part whose children are merely *disabled* is
  unaffected — those children are built and deactivated, so the part counts as
  rendered, survives, and suppresses the parent's sprite fallback.

### Changed

- An animation `ChildOverride` or `ChildTrack` naming a child that no placed
  `Children` row carries is now **skipped** with a single warning logged at
  clip-compile time, instead of throwing. The warning is deduped per
  (clip, reference) on the client — not per placement, and not once more per
  parent for a shared child clip — so fifty placements missing the same
  optional slot log once between them rather than fifty times. A full clip-cache
  invalidation resets the dedup, so a genuine re-compile reports again.
  Skipping is scoped to that one reference: the frame's other
  overrides, its own `Overrides`, and its actions all still apply, and a clip
  with one unresolvable track still plays every other track. A skipped track is
  excluded from the `StartFrame + childLength <= Duration` fit check, since
  there is no child clip to fit.

  Ambiguity (a source child matching more than one placed row) and legacy
  pre-0.7 placements (rows without `sourceValueId` provenance) still throw —
  those are data errors, not absent slots. Export and CLI push validation of
  authored clip graphs is unchanged and still strict.

## [0.9.0] - 2026-07-27

### Breaking

- The renderer reads world object members through generated contract
  interfaces instead of reflecting on property names. A `NeoGeneratedTypes.cs`
  generated before P40 implements none of `INeoWorldObjectValue`,
  `INeoObjectCompositionSource`, `INeoColliderSource`,
  `INeoSortingGroupSource`, or `INeoSpriteObjectValue`, so on this version an
  object renders no composition children, no authored collider, and no
  fallback sprite. Re-export projects and regenerate their C# types after
  upgrading.

  There is deliberately no compatibility fallback: `ReadOptionalProperty`,
  `ReadEnumerableProperty`, `ReadObjectName`, and the rest of the name-keyed
  reflection over world object members are gone, along with the per-object,
  per-spawn `GetProperties()` scan they each cost.

### Added

- Sorting groups. An object whose authored `SortingGroup` is non-null gets a
  `UnityEngine.Rendering.SortingGroup` on its root, taking the sorting layer
  and order from the object layer exactly as a `SpriteRenderer` does, so the
  object and its children sort against the world as one unit. `SortAtRoot`
  maps to `SortingGroup.sortAtRoot` and is read once at spawn.
- Sprite renderer state. Authored `FlipX`, `FlipY`, and `MaskInteraction` are
  applied to the `SpriteRenderer`, and `SortingOrder` is **added** to the draw
  order derived from the object's layer group rather than replacing it.
- `NeoSpriteMaskInteractionIds`, pinning the three `NeoSpriteMaskInteraction`
  option ids authored on the web side, with `Parse` onto
  `UnityEngine.SpriteMaskInteraction`.

### Fixed

- An object or tile layer's authored `SortingOrder` was never honoured.
  `NeoGeneratedTileLayerValue` and `NeoGeneratedObjectLayerValue` reflected a
  property named `Order`, which generated layers do not have — they expose
  `SortingOrder` — so the value was always null and the renderer silently fell
  back to its 1000-per-layer stride. Changing a layer's sorting order now
  moves its content.

### Changed

- A tile rendered through a tile layer link names its GameObject after the
  sprite. It previously preferred a reflected `Name` property on the tile
  value; tiles are not world objects and carry no runtime contract, so there
  is no typed equivalent.

## [0.8.0] - 2026-07-26

### Breaking

- Every Neo-authored system record id now carries a reserved `system_` prefix,
  so the sixteen `NeoSmartTileOptionIds` constants changed. The UUID inside is
  unchanged — the re-identification is a pure prefix transform, so a
  pre-migration id is the new one with `system_` removed.

  This package version must be adopted together with the server-side
  re-identification: a build running 0.7.0 against a re-identified project
  compares smart tile option ids that no longer match, and every rule
  evaluates as if its condition were unset. Re-export projects and regenerate
  their C# types after upgrading.

## [0.7.0] - 2026-07-23

### Breaking

- Advanced the required Unity export contract to schema 12. Schema-11 exports
  are rejected; re-export projects and regenerate their C# types before
  upgrading.

### Added

- Added the `FunctionRef` wire kind, recursive Partial Class metadata, and
  NeoScript UI-body metadata used by Neo object animation clips.
- Sparse Partial Class values now materialize only authored fields, preventing
  recursive clip defaults from creating cyclic change-notification graphs.
- Added the typed `NeoAnimationClip<T>` playback API, deterministic frame
  state machine, client-owned scaled-time runner, and per-target playback
  coordination.
- Object placements now resolve through their stable placement row, clone
  mutable authored subtrees per placement, and preserve `sourceValueId`
  provenance for exact child overrides and embedded child tracks.

## [0.6.3] - 2026-07-23

### Changed

- Updated the Hello World NeoScript and runtime fixtures to contract 3.4's
  compact system protection kinds while retaining world authoring metadata
  required by the Unity runtime.

## [0.6.2] - 2026-07-23

### Changed

- Removed the redundant `contentHashAlgorithm` field from game-save record
  descriptors; content hashes continue to use the canonical SHA-256 contract.

## [0.6.1] - 2026-07-22

### Added

- Abstract read-only members now model getter-only C# contracts, and concrete
  read-only overrides can fulfill compatible abstract Immutable/getter-only
  declarations without a NeoScript getter or per-instance value edge.

### Changed

- Schema validation rejects unimplemented abstract read-only members,
  non-read-only instance-backed overrides, setter-required abstract/interface
  contracts, and defaults on abstract read-only declarations.

## [0.6.0] - 2026-07-22

### Breaking

- Advanced the required Unity export contract to schema 11. Schema-10 exports
  are rejected; re-export projects and regenerate their C# types before
  upgrading.

### Added

- Declaration-backed read-only Immutable Class members now resolve one shared
  primitive or composite default through typed runtime and NeoScript getters,
  while omitting per-instance, constructor, clone, save, and session value
  edges.
- Added explicit instance-surface, stored-instance, and read-only Class schema
  projections plus schema-11 validation for invalid declarations and malformed
  instance data.
- Added NeoScript compiler-revision 2 support for declaration-pinned member
  pointers while retaining legacy revision-1 compatibility and rejecting
  unsupported future IR.

## [0.5.2] - 2026-07-22

### Added

- Generated partial classes can request durable, reload-safe editor artifact
  work during `OnDidSynchronize`, with registered handlers, cancellation,
  deterministic dispatch, and synchronization diagnostics.
- `NeoTileGridAuthoringBinding` now exposes an awaitable, cancellable preview
  refresh result and completion event.

### Changed

- Unity synchronization now waits for generated-artifact handlers and matching
  TileGrid authoring previews before publishing final post-sync success.
- Tile and object layer links now resolve their target layer from class-level
  internal-record relations, including inherited targets, instead of the
  removed per-value `layerClassId` sidecar.
- Generated `NeoTileLayerLink` and `NeoObjectLayerLink` system bases are
  abstract; project-authored concrete link classes provide the target relation.

## [0.5.1] - 2026-07-19

### Added

- Generated tile-layer types can provide custom Unity render targets while Neo
  continues to own initial and incremental tile painting.
- Added per-layer callbacks for target creation, initial rendering, live
  changes, and exactly-once teardown, including target identities and destroy
  reasons.

### Changed

- The Hello World collision layer now attaches its `TilemapCollider2D` through
  its generated layer hook instead of a grid-wide lifecycle display-name check.

## [0.5.0] - 2026-07-19

### Breaking

- Advanced the required Unity export contract to schema 10. Schema-9 exports
  are rejected; re-export projects and regenerate their C# types and
  synchronized values.

### Added

- Member access modifiers. Member and interface-member DTOs require an
  `accessModifierKind` (`public` / `protected` / `private`) and fail fast on a
  missing, non-string, or unknown literal. Generic slot substitution keeps the
  slot's own declared modifier. Generated C# emits the declared keyword and
  omits non-public members from read-only and user interfaces; their
  `NeoField` descriptors are `internal`.
- Adopted the `schemaClassInfo` wire name for constructor/clone class info
  (was `classTypeInfo`); the legacy-field guard rejects the removed key with a
  clear migration error instead of silently deserializing null.

## [0.4.0] - 2026-07-17

### Breaking

- Replaced materialized cloud-save payloads with payload-free metadata plus
  paginated record-head manifests, revision deltas, and selected record states.
  Upgrade Neo Compose server and Unity packages together.

### Changed

- Added bounded sparse, chunked, and staged save writes with durable snapshot
  transition polling/retry support.
- Live save synchronization now emits dirty-field patches so concurrent changes
  to untouched fields survive.
- Updated `NeoSmartTileCondition` constants to the stable UUID option identities
  emitted by Neo Compose format-4 projects.

## [0.3.0] - 2026-07-17

### Breaking

- Advanced the required Unity export contract to schema 9. Schema-8 exports are
  rejected; re-export projects and regenerate their C# types and synchronized
  Unity assets.
- Replaced value-backed tile-grid world metadata with class-backed
  `internalRecordRelations`, covering grid imports and layers, compatible and
  default layers, layer-link targets, and smart-tile neighbors. Generated layer
  APIs now bind authored classes, and tile-grid mutation contexts expose class
  IDs plus optional asset-value overrides; code using the former wrapper and
  value-ID APIs must migrate.

### Added

- Added typed `NeoClassRef<T>` definitions and class-default tile and object
  placement APIs.

## [0.2.1] - 2026-07-16

### Added

- Added incremental Unity Editor synchronization using cached export manifests
  and bounded snapshot batches.

### Changed

- Reduced runtime save I/O by suppressing semantic no-op writes and loading full
  save snapshots only when needed.
- Added save partition-home metadata required by copy-on-write snapshot storage.

### Fixed

- Fixed incremental value deltas mutating a detached JSON object instead of the
  cached project document.

## [0.2.0] - 2026-07-15

### Breaking

- Introduced the Class/Member runtime and wire vocabulary and advanced the
  required Unity export contract to schema 8.
- Renamed the schema model base and authoring marker to `NeoSchemaClass`.
- Removed schema-7 compatibility; projects and local saves must be refreshed.

## [0.1.0]

### Added

- Initial scaffold.
- Added schema-v6 `NSFunction` DTOs, generated-call runtime wrappers, typed
  NeoScript action returns, and exactly-once nested/deferred continuation
  dispatch across native and NeoScript Functions.
