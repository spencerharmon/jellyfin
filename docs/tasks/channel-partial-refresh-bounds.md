# Bounded non-authoritative channel hydration

## Contract

`ChannelManager.RefreshLatestChannelItems` consumes `ISupportsLatestMedia.GetLatestMedia`,
not `IChannel.GetChannelItems`. A latest page is a non-authoritative projection: hydrate
its members only, never enumerate persisted IDs, prune missing members, or descend into
returned folders. The private method returns only the hydrated members. Public latest
queries retain the existing DateCreated ordering (and trailer PremiereDate/ProductionYear
ordering), pagination and repository user filters, with an explicit `ItemIds` restriction
to the refreshed set. Empty pages/intersections return before querying the repository;
an empty `ItemIds` would otherwise mean the entire catalogue.

`IChannelItemRefreshManager` remains the targeted hydration service. It and latest use
the same entity materializer with `authoritativeParent: false`. Existing same-channel
folder parents are resolved by ID and retained, so metadata refresh can still derive
an episode's season/series. IDs, user-data keys and user state are not replaced. No
new store, endpoint, plugin API, or refresh queue is introduced. Ordinary folder
`GetChannelItemsInternal` still performs authoritative reconciliation and pruning.

Refresh persistence is serialized with ordinary folder reconciliation, including the
folder snapshot fetch, to avoid racing interactive writes/deletes. Cancellation is
checked at entry and per hydrated item. This is not a transaction: members already
hydrated before cancellation remain, but no unrelated item is removed.

## Compatibility and bounds

- Manager work for latest/targeted-capable providers is proportional to supplied members
  and the ancestors needed by existing metadata methods, independent of stored catalogue
  size. Only exact member IDs enter the latest result query, including its total count.
- Latest providers receive the requesting user ID when available. Channels without
  `ISupportsLatestMedia` are not root-scanned for a latest refresh. Folder browsing remains
  available through its existing authoritative API.
- No parent information is invented: `ChannelItemInfo` has no parent-ID contract. An
  existing valid same-channel parent is retained; a new item (or invalid/missing parent)
  uses the channel root until an authoritative folder browse establishes hierarchy.
- The existing targeted-service fallback for plugins without `IChannelItemRefresh`
  still searches the provider's root response. It does not enumerate persisted items,
  reconcile that response, or recursively discover folders. Providers needing bounded
  single-key **provider-side** cost must implement the existing targeted interface.
- Latest folder entries are hydrated, not traversed. A provider must put the playable
  latest entries in `GetLatestMedia`, rather than relying on discovery under its folders.
- Existing authoritative folder cache semantics and deletion options are unchanged.
  Latest pages deliberately do not share the authoritative root snapshot cache.

## Re-run

From the hive, use:

```sh
beehive submodule worktree exec jellyfin bee-channel-partial-refresh-bounds -- ./scripts/tests/channel-partial-refresh-bounds.test.sh
```

Within an ordinary checkout/CI, the task Check is
`./scripts/tests/channel-partial-refresh-bounds.test.sh` (SDK selected by `global.json`,
Python 3 for TRX validation). It runs real .NET tests and demands exactly 19 manager
results and 1 server result, all passed, none skipped. Missing/empty/stale-filter TRX
results fail closed. All rig state is beneath a unique temporary directory removed
by the script's exit trap. No deployment, external server URL or credentials are used.

Manager doubles instrument repository operations against 41- and 10,001-item catalogues:
latest disjoint/empty pages, folders, ordering/offset/limits, explicit IDs, cancellation,
ordinary plugins, targeted hydration, concurrent targeted/folder refresh and authoritative
pruning. The eight pre-existing targeted dispatch/cache tests remain in the gate.

The server regression uses the real Jellyfin TestServer, DI-registered manager, SQLite
repository, metadata services, authentication and HTTP DTO/user-data reads. It persists
12 movies + 12 episodes + series/season, sets played/favorite/resume state, runs successive
latest pages/empty response and targeted refresh, then asserts every item survives with
identity, parentage and user state intact. Fresh EF-context reads confirm persisted
parent/season/series rows, bypassing the library object cache.

## Phantom patch-stack handoff

This change is based on fork tip `9510a2c53b67fec5ae107ef36413785ee31b7826`
(v10.11.11, already containing the targeted-refresh service). The exact delivery commit
is recorded in the hive change doc
`submodules/jellyfin/docs/bee-channel-partial-refresh-bounds-channel-partial-refresh-bounds.md`.
Export that commit for the reproducible patch stack; its production delta is solely
`src/Jellyfin.LiveTv/Channels/ChannelManager.cs` and its remaining files are tests/docs.

**Replace**, do not stack on top of, Phantom's
`0007-Keep-channel-hierarchy-during-latest-and-item-refresh.patch`. This implementation
retains its valid-parent intent but removes the latest reconciliation path entirely;
there is no parent-chain keep-set/prune helper to preserve. When replacing 0007, also
remove its helper-only `ChannelManagerHierarchyTests` (their removed subjects are
covered by actual manager/HTTP tests here). Keep earlier targeted-service patches.
Run the test gate against the assembled stack before repinning the server source/image.
This task does not publish an image, deploy, or change the active color.
