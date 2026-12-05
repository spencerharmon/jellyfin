# Bounded non-authoritative channel hydration

## Contract

`ChannelManager.RefreshLatestChannelItems` consumes the existing
`ISupportsLatestMedia.GetLatestMedia` contract. A latest response is **not** an
authoritative folder listing. Only those returned members are hydrated; folders
are never expanded. The folder-response disk cache is not used by latest (a cached
folder snapshot and a latest page are different data).

`GetLatestChannelItemsInternal` queries the repository with the refreshed IDs,
intersected with any caller-supplied `ItemIds`. Empty responses/intersections return
immediately: an empty repository ID filter would mean the entire catalogue.
Existing date-created ordering, the trailer premiere-date ordering, pagination,
user filters and DTO processing remain in the repository pipeline, restricted to
that ID set. No `GetItemIds`, prune, whole-root result, or hierarchy discovery is
performed by latest hydration. Work is proportional to the provider response and
those items' ancestry, not the persisted catalogue size.

The existing `IChannelItemRefreshManager` implementation and latest share the
same entity-hydration method with a non-authoritative parent flag. An existing
same-channel live folder parent is retained. This protects episode
`ParentId`/`SeasonId`/`SeriesId`/`SeriesPresentationUniqueKey` and stable user-data
keys. No new store, queue, endpoint or plugin interface is introduced. A private
persistence mutex serializes these writes with interactive authoritative
reconciliation; provider I/O remains outside it. Cancellation can leave an
already-refreshed prefix, but cannot cause pruning or reparenting.

Ordinary `GetChannelItemsInternal` still treats its folder response as
authoritative and deletes missing immediate members. Do **not** feed a partial
page into that method expecting these guarantees. Legacy per-item providers
without `IChannelItemRefresh` keep their existing single root-response lookup;
there is no recursive discovery or repository catalogue scan in that fallback.
Providers needing bounded key lookup should implement `IChannelItemRefresh`.

A brand-new flattened item with no persisted parent retains the existing root
fallback. `ChannelItemInfo` has no external-parent contract: core cannot infer
arbitrary plugin ancestry. Hydrate a new hierarchy via its ordinary authoritative
folder path before targeted episode updates; existing hierarchies are preserved
without traversing or rebuilding them.

## Executable regression

From the bee worktree:

```
beehive submodule worktree exec jellyfin bee-channel-partial-refresh-bounds -- ./scripts/tests/channel-partial-refresh-bounds.test.sh
```

The harness requires .NET 9 and Python 3, runs the real xUnit projects, and checks
TRX totals, executed/passed counts, individual results and every non-success
counter. Missing tests, skips, nonzero test exits and incomplete reports fail.
It currently requires 19 manager/service cases and one owned-server case; update
the accounting deliberately when adding tests.

- Instrumented library/plugin doubles seed 403 and 40,003 persisted entities
  (movies, series, seasons, episodes). Two-item disjoint pages, empty pages,
  new members, folder entries, ordering/limits/ID intersection, the channel-list
  refresh flag, targeted writes, cancellation before/during hydration, and
  concurrent interactive folder refresh exercise actual manager entrypoints.
  Broad repository operations fail; key lookups have a response-sized budget.
  An authoritative-folder case must still delete 99 absent episodes.
- The owned `JellyfinApplicationFactory` rig boots a real in-process HTTP server,
  SQLite database, library, user-data services and manager. Only the content
  plugin is synthetic. It seeds 24 movies and 24 episodes under a season/series,
  calls `/Channels/Items/Latest` for disjoint pages and an empty page, and invokes
  the registered `IChannelItemRefreshManager` for movie/episode updates. It checks
  survivors directly from the repository and through HTTP detail endpoints,
  checks episode ancestry, and compares real database user-data rows before/after.
- The script strips inherited `JELLYFIN_*` deployment settings and uses its own
  temporary data/config/cache. It accepts no production endpoint or credential.

## Phantom patch-stack integration

This change supersedes the **whole** of
`0007-Keep-channel-hierarchy-during-latest-and-item-refresh.patch`, not just its
prune loop. That patch preserves ancestry but still enumerates and deletes absent
root members, and retains recursive folder discovery. Replace it with this
change (including the executable tests); do not apply both implementations or
retain its helper-only hierarchy tests as proof of bounded refresh. The beehive
change record links the exact exportable Jellyfin commit.

Phantom can restore its `ISupportsLatestMedia` opt-in once its bounded
`GetLatestMedia` implementation is ready. A bounded warmup must use the existing
`IChannelItemRefreshManager`, not the authoritative folder API with a `LIMIT`.
No image, deployment, or active-color flip is performed by this source change.
