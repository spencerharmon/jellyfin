# p0-channel-catalogue-search-projection

Native prerequisite for `phantom-library:p0-intent-bounded-probing`. Before this change,
`ChannelManager.GetChannelItemsInternal` treated every fresh `IChannel.GetChannelItems`
response as an authoritative folder snapshot. It deleted persisted children that were
absent from the response, and on a cache hit it returned the folder's global persisted
children. As a result, a channel could not both persist unknown/dormant titles (for
search) and browse only playable ones.

## Contract (additive, opt-in)

- `MediaBrowser.Controller.Channels.IChannelCatalogue` (new, optional on an `IChannel`):
  `Task<ChannelItemResult> GetCatalogueItems(InternalChannelItemQuery q, CancellationToken)`.
  It returns the canonical, user-independent children of `q.FolderId` (null means root).
  `q.UserId` is always empty and no paging is applied.
- `MediaBrowser.Controller.Channels.IChannelCatalogueSyncManager` (new, a DI sibling of
  `IChannelManager`, implemented by `ChannelManager`):
  `SyncChannelCatalogueAsync(Guid channelId, Guid folderId /*Empty=root*/, bool recursive, ct)`
  returns `ChannelCatalogueSyncResult { Folders, Items, Removed }`. It throws
  `InvalidOperationException` for a channel that does not opt in.

## Semantics for an opting-in channel

- **Canonical sync** persists each folder's canonical children with authoritative parents,
  so every BaseItem gets a stable id (`GetIdToHash` is unchanged) and the real
  Series→Season→Episode hierarchy. It walks breadth-first when `recursive`. Removals are
  applied **after** the walk, against every id the walk persisted. A child of a synced
  folder that appears nowhere in the walk is deleted, which is a genuine canonical
  removal, and deleting a folder cascades to its descendants. An item that only moved
  (for example, a flattened episode first persisted at the root by a browse) is re-homed
  with the same id and the same user data. The sync does not read or write the browse
  cache.
- **Browse** (`GET /Channels/{id}/Items`, including `folderId`) treats
  `IChannel.GetChannelItems` as a non-authoritative projection that may be filtered per
  user.
  - On a cache miss, projected items are upserted with `authoritativeParent:false`, so an
    existing item keeps its live parent, including the channel root.
  - On a cache hit, ids are recomputed from the cached infos without any DB write.
  - In both cases the result is `ItemIds = projected ∩ caller ids`, with the parent
    restriction lifted (the ids already scope the result). An empty projection returns an
    empty result and never issues an unfiltered repository query.
  - A browse **never deletes**. Canonical-only records therefore never leak into a cached
    browse, and one user's hide or filter cannot remove another user's records.
- The browse cache is partitioned per user for catalogue channels that do not implement
  `IHasCacheKey`. Phantom already implements `IHasCacheKey`, and that is respected.
- Missing identity keys (`PresentationUniqueKey`, `SeriesId`, `SeasonId`,
  `SeriesPresentationUniqueKey`) are filled at persist time for catalogue channels. Before
  this, a newly persisted title carried a null `PresentationUniqueKey` until its queued
  metadata refresh ran. User-scoped search groups by that key, so every not-yet-refreshed
  title collapsed into **one** search hit; this was observed as flaky series/season/episode
  invisibility in the rig. At 4M titles that refresh queue lags for hours. Existing keys are
  never overwritten.

## Unchanged

- Channels that do not implement `IChannelCatalogue` keep the original behaviour: an
  authoritative fresh browse prunes absent children, and a cache hit returns the persisted
  children. The rig's `NonOptingInChannel_*` case checks this.
- Latest (`ISupportsLatestMedia`), `IChannelItemRefreshManager`, `RequiresOpening`
  static/dynamic media sources, and movie/episode playback paths are unchanged.
- One general change: the non-authoritative parent-keep rule now also keeps a channel-root
  parent. Latest and targeted refresh always pass the root as the parent, so this is a
  no-op for them.
- Constraint (core, pre-existing): deleting a channel `Video` calls `Guid.Parse` on its
  media source ids (subtitle/attachment cache paths). Catalogue channels must therefore
  emit GUID `MediaSourceInfo.Id`s, otherwise the canonical removal of that item throws.

## Consumer integration (Phantom)

1. Implement `IChannelCatalogue` on `PhantomMoviesChannel` and `PhantomShowsChannel`.
   `GetCatalogueItems(root)` returns the full catalogue, which is today's `__search_sync_*`
   emission and includes unknown/dormant titles. A series or season folder returns its
   canonical seasons and episodes.
2. Keep `GetChannelItems` as the playable, per-user (hidden-set) projection, and delete the
   `__search_sync_*` sentinel folders together with the userless-warmup full-catalogue
   special case (`ChannelWarmupScope`). Both are superseded and no longer needed to avoid
   deletes.
3. Have the warmup or discovery task call
   `IChannelCatalogueSyncManager.SyncChannelCatalogueAsync(channelId, Guid.Empty, recursive:false)`
   for the root. On series open, use `recursive:true` or the series BaseItem id as the
   folder, so the catalogue is not expanded wholesale.
4. Patch stack: on top of phantom's `scripts/jellyfin-patches` 0001–0007 (v10.11.9), add
   the fork's `channel-partial-refresh-bounds` commit `539d527396` and then this commit,
   both exported with `git format-patch -1 <sha>`. Both commits touch only `ChannelManager`,
   the two new Controller interfaces, a DI registration, and tests.

## Evidence

`./scripts/tests/channel-catalogue-projection.test.sh` does the following:

- Builds and runs the real `Jellyfin.LiveTv.Tests` channel manager suites: 19 existing
  refresh/hierarchy cases.
- Runs the owned-server `Jellyfin.Server.Integration.Tests` cases on a real HTTP server
  with SQLite, authentication, SearchEngine and ChannelManager. Only the content plugin is
  synthetic. There are six named catalogue cases plus the existing partial-refresh server
  case.
- Enforces strict TRX accounting: exact non-zero totals, all passed, and every named case
  must appear in the results.

Negative control: with the projection branch disabled, five of the six catalogue cases
fail and the legacy case passes.
