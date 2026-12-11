# Canonical channel catalogue vs. per-user browse projection

## Problem

`ChannelManager.GetChannelItemsInternal` treats every folder response as authoritative:
on a cache miss it deletes persisted children absent from the response; on a cache hit
it returns all persisted children of the folder. A channel whose browse view is a
filtered (e.g. playable-only, per-user) subset of its catalogue therefore either deletes
its dormant titles (they vanish from native search and lose their BaseItem ids/user data)
or, after a canonical persist, leaks the whole catalogue into cached browse.

## Contract (additive, opt-in)

- `MediaBrowser.Controller.Channels.ISupportsCanonicalCatalogue` — optional `IChannel`
  capability: `GetCanonicalChannelItems(InternalChannelItemQuery{FolderId, UserId=Empty})`
  returns the complete, unfiltered immediate children of a folder.
- `MediaBrowser.Controller.Channels.IChannelCatalogueSyncManager` — new sibling service
  (registered from `ChannelManager`, like `IChannelItemRefreshManager`; `IChannelManager`
  is unchanged): `SyncCanonicalCatalogueAsync(channelId, externalFolderId|null, recursive)`.
  Persists canonical children with authoritative parents (stable ids, series/season/episode
  hierarchy) and deliberately deletes children of the *synced* folders that no synced
  canonical snapshot lists. Folders not walked are untouched. Returns counts.
- `RefreshChannels` (scheduled task `RefreshInternetChannels`) runs a root-level,
  non-recursive canonical sync for opted-in channels (canonical warmup, proportional to the
  root). Deeper levels are synced by the plugin calling the sync manager (e.g. a series'
  subtree on demand or in its own bounded background job).
- For an opted-in channel, `IChannel.GetChannelItems` is a **per-user browse projection**:
  - cache key always includes the user id (no cross-user cache sharing);
  - cache miss: returned members are persisted *non-authoritatively* (an existing canonical
    parent is kept, so a flattened episode stays in its season); **nothing is deleted**;
  - cache hit: no provider call and no writes; the stable ids of the cached projection are
    computed (`GetChannelItemId`, same hash as persistence);
  - both paths query the repository with `ItemIds = projection ∩ caller ItemIds`,
    `ChannelIds = [channel]`, no parent restriction; user filters/sort/paging still apply;
    an empty projection returns empty (never an unfiltered query).
- Non-opting-in channels: byte-for-byte the previous semantics (authoritative prune on miss,
  persisted children on hit). `IChannelItemRefreshManager`, latest hydration and
  `RequiresOpening`/media-source paths are unchanged.

Native search needs no change: persisted channel items have the channel as TopParent and
channels are user views, so `/Search/Hints` and `/Items?searchTerm=` find them.

## Tradeoffs / plugin obligations

- A canonical sync is authoritative for the folders it walks. An item the browse projection
  placed directly under the root (a flattened member that was *new* at the time) and that the
  canonical root does not list will be removed by a root sync; canonical-sync its real parent
  first (or recursively) so it is re-homed and kept.
- A cache hit does not re-persist projected members that were deleted in the meantime; they
  are simply absent until the next miss (cache TTL 3h, or invalidate the channel cache).
- The fallback in `RefreshChannelItemAsync` (no `IChannelItemRefresh`) still scans the
  browse root; opted-in channels should implement `IChannelItemRefresh`.

## Executable regression

`./scripts/tests/channel-catalogue-projection.test.sh` builds `Jellyfin.Server`, then runs:

- `ChannelCatalogueProjectionServerTests` (4, owned in-process server: real HTTP/auth,
  SQLite library DB, ChannelManager, scheduled task, search; owned synthetic channel):
  unknown titles search-visible via `/Search/Hints` and `/Items?searchTerm=` but absent from
  `/Channels/{id}/Items` on miss, repeated hits and invalidated cache; series→season→episode
  ids/hierarchy (`SeasonId`/`SeriesId`/`ParentId`); per-user filtering with two real users and
  persisted user data; deliberate scoped canonical removal; non-opt-in channel still prunes.
- the existing `ChannelPartialRefreshBoundsTests|ChannelManagerRefreshTests` (19) and
  `ChannelPartialRefreshServerTests` (1).

Strict TRX accounting (exact totals, no skips) and the named cases must execute.

## Phantom patch-stack integration

Export this commit as one patch after the `channel-partial-refresh-bounds` patch (it applies
on top of that tree, base `phantom-library/patch-base-10.11.9`). Consumer wiring in the
Phantom channel: implement `ISupportsCanonicalCatalogue` returning the full catalogue
(replacing the unconsumed `__search_sync_*` emissions), keep `GetChannelItems` playable-only,
and use `IChannelCatalogueSyncManager` for deeper canonical levels.
