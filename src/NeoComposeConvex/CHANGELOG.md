# Changelog

## [0.7.2] - 2026-12-16

- Fixed Unity 7 nullable warnings for optional device and platform metadata when forking a live save.

## [0.7.1] - 2026-12-16

- Moved IDE projects outside the package so Unity 7 can restore the runtime and test assemblies.

## [0.7.0] - 2026-10-05

### Breaking

- Requires `com.ryanbliss.neocompose` 0.58.0. The editor assembly `NeoCompose.Unity.Convex.Editor` and `ConvexEditorRealtimeProvider` are removed, since the Neo Compose window no longer holds a realtime subscription. `ConvexRealtimeProvider.SubscribeRaw` went with them.

## [0.6.0] - 2026-10-04

- Carry member-listener records and Save format capabilities through realtime manifests, deltas, and listener patches. Requires NeoCompose 0.57.0.

## [0.5.0] - 2026-07-19

### Breaking

- Requires `com.ryanbliss.neocompose` 0.5.0 and schema-10 project exports with
  required member access modifiers.

## [0.4.0] - 2026-07-17

### Breaking

- Requires `com.ryanbliss.neocompose` 0.4.0 and its normalized, payload-free
  record-head save protocol.

### Changed

- Realtime synchronization now follows paginated manifests and deltas, hydrates
  selected record states, and carries dirty-field live patches through bounded
  sparse/chunked writes and durable snapshot transitions.

## [0.3.0] - 2026-07-17

### Breaking

- Requires `com.ryanbliss.neocompose` 0.3.0 and schema-9 project exports with
  class-backed tile-grid relations. Re-export projects and regenerate their C#
  types and synchronized Unity assets before upgrading.

## [0.2.1] - 2026-07-16

### Changed

- Updated the realtime package for payload-light save listing, on-demand
  snapshot loading, and save partition-home metadata.
- Requires `com.ryanbliss.neocompose` 0.2.1.

## [0.2.0] - 2026-07-15

### Breaking

- Updated the realtime synchronization contract for the Neo Compose Class/Member
  runtime vocabulary and Unity export schema 8.
- Requires `com.ryanbliss.neocompose` 0.2.0; schema-7 runtime exports are no
  longer accepted.

## [0.1.0]

### Added

- Initial Convex realtime synchronization package.
