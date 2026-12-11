#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Movie = MediaBrowser.Controller.Entities.Movies.Movie;
using MusicAlbum = MediaBrowser.Controller.Entities.Audio.MusicAlbum;
using Season = MediaBrowser.Controller.Entities.TV.Season;
using Series = MediaBrowser.Controller.Entities.TV.Series;

namespace Jellyfin.LiveTv.Channels
{
    /// <summary>
    /// The LiveTV channel manager.
    /// </summary>
    public class ChannelManager : IChannelManager, IChannelItemRefreshManager, IChannelCatalogueSyncManager, IDisposable
    {
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IDtoService _dtoService;
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger<ChannelManager> _logger;
        private readonly IServerConfigurationManager _config;
        private readonly IFileSystem _fileSystem;
        private readonly IProviderManager _providerManager;
        private readonly IMemoryCache _memoryCache;
        private readonly AsyncNonKeyedLocker _resourcePool = new(1);
        // Serialize persistence with interactive reconciliation, not provider I/O.
        private readonly AsyncNonKeyedLocker _refreshPool = new(1);
        private readonly JsonSerializerOptions _jsonOptions = JsonDefaults.Options;
        private bool _disposed = false;

        /// <summary>
        /// Initializes a new instance of the <see cref="ChannelManager"/> class.
        /// </summary>
        /// <param name="userManager">The user manager.</param>
        /// <param name="dtoService">The dto service.</param>
        /// <param name="libraryManager">The library manager.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="config">The server configuration manager.</param>
        /// <param name="fileSystem">The filesystem.</param>
        /// <param name="userDataManager">The user data manager.</param>
        /// <param name="providerManager">The provider manager.</param>
        /// <param name="memoryCache">The memory cache.</param>
        /// <param name="channels">The channels.</param>
        public ChannelManager(
            IUserManager userManager,
            IDtoService dtoService,
            ILibraryManager libraryManager,
            ILogger<ChannelManager> logger,
            IServerConfigurationManager config,
            IFileSystem fileSystem,
            IUserDataManager userDataManager,
            IProviderManager providerManager,
            IMemoryCache memoryCache,
            IEnumerable<IChannel> channels)
        {
            _userManager = userManager;
            _dtoService = dtoService;
            _libraryManager = libraryManager;
            _logger = logger;
            _config = config;
            _fileSystem = fileSystem;
            _userDataManager = userDataManager;
            _providerManager = providerManager;
            _memoryCache = memoryCache;
            Channels = channels.ToArray();
        }

        internal IChannel[] Channels { get; }

        private static TimeSpan CacheLength => TimeSpan.FromHours(3);

        /// <inheritdoc />
        public bool EnableMediaSourceDisplay(BaseItem item)
        {
            var internalChannel = _libraryManager.GetItemById(item.ChannelId);
            var channel = Channels.FirstOrDefault(i => GetInternalChannelId(i.Name).Equals(internalChannel.Id));

            return channel is not IDisableMediaSourceDisplay;
        }

        /// <inheritdoc />
        public bool CanDelete(BaseItem item)
        {
            var internalChannel = _libraryManager.GetItemById(item.ChannelId);
            var channel = Channels.FirstOrDefault(i => GetInternalChannelId(i.Name).Equals(internalChannel.Id));

            return channel is ISupportsDelete supportsDelete && supportsDelete.CanDelete(item);
        }

        /// <inheritdoc />
        public Task DeleteItem(BaseItem item)
        {
            var internalChannel = _libraryManager.GetItemById(item.ChannelId);
            if (internalChannel is null)
            {
                throw new ArgumentException(nameof(item.ChannelId));
            }

            var channel = Channels.FirstOrDefault(i => GetInternalChannelId(i.Name).Equals(internalChannel.Id));

            if (channel is not ISupportsDelete supportsDelete)
            {
                throw new ArgumentException(nameof(channel));
            }

            return supportsDelete.DeleteItem(item.ExternalId, CancellationToken.None);
        }

        private IEnumerable<IChannel> GetAllChannels()
        {
            return Channels
                .OrderBy(i => i.Name);
        }

        /// <summary>
        /// Get the installed channel IDs.
        /// </summary>
        /// <returns>An <see cref="IEnumerable{T}"/> containing installed channel IDs.</returns>
        public IEnumerable<Guid> GetInstalledChannelIds()
        {
            return GetAllChannels().Select(i => GetInternalChannelId(i.Name));
        }

        /// <inheritdoc />
        public async Task<QueryResult<Channel>> GetChannelsInternalAsync(ChannelQuery query)
        {
            var user = query.UserId.IsEmpty()
                ? null
                : _userManager.GetUserById(query.UserId);

            var channels = await GetAllChannelEntitiesAsync()
                .OrderBy(i => i.SortName)
                .ToListAsync()
                .ConfigureAwait(false);

            if (query.IsRecordingsFolder.HasValue)
            {
                var val = query.IsRecordingsFolder.Value;
                channels = channels.Where(i =>
                {
                    try
                    {
                        return (GetChannelProvider(i) is IHasFolderAttributes hasAttributes
                            && hasAttributes.Attributes.Contains("Recordings", StringComparison.OrdinalIgnoreCase)) == val;
                    }
                    catch
                    {
                        return false;
                    }
                }).ToList();
            }

            if (query.SupportsLatestItems.HasValue)
            {
                var val = query.SupportsLatestItems.Value;
                channels = channels.Where(i =>
                {
                    try
                    {
                        return GetChannelProvider(i) is ISupportsLatestMedia == val;
                    }
                    catch
                    {
                        return false;
                    }
                }).ToList();
            }

            if (query.SupportsMediaDeletion.HasValue)
            {
                var val = query.SupportsMediaDeletion.Value;
                channels = channels.Where(i =>
                {
                    try
                    {
                        return GetChannelProvider(i) is ISupportsDelete == val;
                    }
                    catch
                    {
                        return false;
                    }
                }).ToList();
            }

            if (query.IsFavorite.HasValue)
            {
                var val = query.IsFavorite.Value;
                channels = channels.Where(i => _userDataManager.GetUserData(user, i).IsFavorite == val)
                    .ToList();
            }

            if (user is not null)
            {
                var userId = user.Id.ToString("N", CultureInfo.InvariantCulture);
                channels = channels.Where(i =>
                {
                    if (!i.IsVisible(user))
                    {
                        return false;
                    }

                    try
                    {
                        return GetChannelProvider(i).IsEnabledFor(userId);
                    }
                    catch
                    {
                        return false;
                    }
                }).ToList();
            }

            var all = channels;
            var totalCount = all.Count;

            if (query.StartIndex.HasValue || query.Limit.HasValue)
            {
                int startIndex = query.StartIndex ?? 0;
                int count = query.Limit is null ? totalCount - startIndex : Math.Min(query.Limit.Value, totalCount - startIndex);
                all = all.GetRange(startIndex, count);
            }

            if (query.RefreshLatestChannelItems)
            {
                foreach (var item in all)
                {
                    await RefreshLatestChannelItems(GetChannelProvider(item), CancellationToken.None).ConfigureAwait(false);
                }
            }

            return new QueryResult<Channel>(
                query.StartIndex,
                totalCount,
                all);
        }

        /// <inheritdoc />
        public async Task<QueryResult<BaseItemDto>> GetChannelsAsync(ChannelQuery query)
        {
            var user = query.UserId.IsEmpty()
                ? null
                : _userManager.GetUserById(query.UserId);

            var internalResult = await GetChannelsInternalAsync(query).ConfigureAwait(false);

            var dtoOptions = new DtoOptions();

            // TODO Fix The co-variant conversion (internalResult.Items) between Folder[] and BaseItem[], this can generate runtime issues.
            var returnItems = _dtoService.GetBaseItemDtos(internalResult.Items, dtoOptions, user);

            var result = new QueryResult<BaseItemDto>(
                query.StartIndex,
                internalResult.TotalRecordCount,
                returnItems);

            return result;
        }

        /// <summary>
        /// Refreshes the associated channels.
        /// </summary>
        /// <param name="progress">The progress.</param>
        /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
        /// <returns>The completed task.</returns>
        public async Task RefreshChannels(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var allChannelsList = GetAllChannels().ToList();

            var numComplete = 0;

            foreach (var channelInfo in allChannelsList)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    await GetChannel(channelInfo, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error getting channel information for {0}", channelInfo.Name);
                }

                numComplete++;
                double percent = (double)numComplete / allChannelsList.Count;
                progress.Report(100 * percent);
            }

            progress.Report(100);
        }

        private async IAsyncEnumerable<Channel> GetAllChannelEntitiesAsync()
        {
            foreach (IChannel channel in GetAllChannels())
            {
                yield return GetChannel(GetInternalChannelId(channel.Name)) ?? await GetChannel(channel, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private MediaSourceInfo[] GetSavedMediaSources(BaseItem item)
        {
            var path = Path.Combine(item.GetInternalMetadataPath(), "channelmediasourceinfos.json");

            try
            {
                var bytes = File.ReadAllBytes(path);
                return JsonSerializer.Deserialize<MediaSourceInfo[]>(bytes, _jsonOptions)
                    ?? Array.Empty<MediaSourceInfo>();
            }
            catch
            {
                return Array.Empty<MediaSourceInfo>();
            }
        }

        private async Task SaveMediaSources(BaseItem item, List<MediaSourceInfo> mediaSources)
        {
            var path = Path.Combine(item.GetInternalMetadataPath(), "channelmediasourceinfos.json");

            if (mediaSources is null || mediaSources.Count == 0)
            {
                try
                {
                    _fileSystem.DeleteFile(path);
                }
                catch
                {
                }

                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            FileStream createStream = AsyncFile.Create(path);
            await using (createStream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(createStream, mediaSources, _jsonOptions).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public IEnumerable<MediaSourceInfo> GetStaticMediaSources(BaseItem item, CancellationToken cancellationToken)
        {
            IEnumerable<MediaSourceInfo> results = GetSavedMediaSources(item);

            return results
                .Select(i => NormalizeMediaSource(item, i))
                .ToList();
        }

        /// <summary>
        /// Gets the dynamic media sources based on the provided item.
        /// </summary>
        /// <param name="item">The item.</param>
        /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
        /// <returns>The task representing the operation to get the media sources.</returns>
        public async Task<IEnumerable<MediaSourceInfo>> GetDynamicMediaSources(BaseItem item, CancellationToken cancellationToken)
        {
            var channel = GetChannel(item.ChannelId);
            var channelPlugin = GetChannelProvider(channel);

            IEnumerable<MediaSourceInfo> results;

            if (channelPlugin is IRequiresMediaInfoCallback requiresCallback)
            {
                results = await GetChannelItemMediaSourcesInternal(requiresCallback, item.ExternalId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                results = Enumerable.Empty<MediaSourceInfo>();
            }

            return results
                .Select(i => NormalizeMediaSource(item, i))
                .ToList();
        }

        private async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaSourcesInternal(IRequiresMediaInfoCallback channel, string id, CancellationToken cancellationToken)
        {
            if (_memoryCache.TryGetValue(id, out List<MediaSourceInfo> cachedInfo))
            {
                return cachedInfo;
            }

            var mediaInfo = await channel.GetChannelItemMediaInfo(id, cancellationToken)
                   .ConfigureAwait(false);
            var list = mediaInfo.ToList();
            _memoryCache.Set(id, list, DateTimeOffset.UtcNow.AddMinutes(5));

            return list;
        }

        private static MediaSourceInfo NormalizeMediaSource(BaseItem item, MediaSourceInfo info)
        {
            info.RunTimeTicks ??= item.RunTimeTicks;

            return info;
        }

        private async Task<Channel> GetChannel(IChannel channelInfo, CancellationToken cancellationToken)
        {
            var parentFolderId = Guid.Empty;

            var id = GetInternalChannelId(channelInfo.Name);

            var path = Channel.GetInternalMetadataPath(_config.ApplicationPaths.InternalMetadataPath, id);

            var isNew = false;
            var forceUpdate = false;

            var item = _libraryManager.GetItemById(id) as Channel;

            if (item is null)
            {
                var info = Directory.CreateDirectory(path);
                item = new Channel
                {
                    Name = channelInfo.Name,
                    Id = id,
                    DateCreated = info.CreationTimeUtc,
                    DateModified = info.LastWriteTimeUtc
                };

                isNew = true;
            }

            if (!string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                isNew = true;
            }

            item.Path = path;

            if (!item.ChannelId.Equals(id))
            {
                forceUpdate = true;
            }

            item.ChannelId = id;

            if (!item.ParentId.Equals(parentFolderId))
            {
                forceUpdate = true;
            }

            item.ParentId = parentFolderId;

            item.OfficialRating = GetOfficialRating(channelInfo.ParentalRating);
            item.Overview = channelInfo.Description;

            if (string.IsNullOrWhiteSpace(item.Name))
            {
                item.Name = channelInfo.Name;
            }

            if (isNew)
            {
                item.OnMetadataChanged();
                _libraryManager.CreateItem(item, null);
            }

            await item.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    ForceSave = !isNew && forceUpdate
                },
                cancellationToken).ConfigureAwait(false);

            return item;
        }

        private static string GetOfficialRating(ChannelParentalRating rating)
        {
            return rating switch
            {
                ChannelParentalRating.Adult => "XXX",
                ChannelParentalRating.UsR => "R",
                ChannelParentalRating.UsPG13 => "PG-13",
                ChannelParentalRating.UsPG => "PG",
                _ => null
            };
        }

        /// <summary>
        /// Gets a channel with the provided Guid.
        /// </summary>
        /// <param name="id">The Guid.</param>
        /// <returns>The corresponding channel.</returns>
        public Channel GetChannel(Guid id)
        {
            return _libraryManager.GetItemById(id) as Channel;
        }

        /// <inheritdoc />
        public Channel GetChannel(string id)
        {
            return _libraryManager.GetItemById(id) as Channel;
        }

        /// <inheritdoc />
        public ChannelFeatures[] GetAllChannelFeatures()
        {
            return _libraryManager.GetItemIds(
                new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Channel },
                    OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) }
                }).Select(i => GetChannelFeatures(i)).ToArray();
        }

        /// <inheritdoc />
        public ChannelFeatures GetChannelFeatures(Guid? id)
        {
            if (!id.HasValue)
            {
                throw new ArgumentNullException(nameof(id));
            }

            var channel = GetChannel(id.Value);
            var channelProvider = GetChannelProvider(channel);

            return GetChannelFeaturesDto(channel, channelProvider, channelProvider.GetChannelFeatures());
        }

        /// <summary>
        /// Gets the provided channel's supported features.
        /// </summary>
        /// <param name="channel">The channel.</param>
        /// <param name="provider">The provider.</param>
        /// <param name="features">The features.</param>
        /// <returns>The supported features.</returns>
        public ChannelFeatures GetChannelFeaturesDto(
            Channel channel,
            IChannel provider,
            InternalChannelFeatures features)
        {
            var supportsLatest = provider is ISupportsLatestMedia;

            return new ChannelFeatures(channel.Name, channel.Id)
            {
                CanFilter = !features.MaxPageSize.HasValue,
                ContentTypes = features.ContentTypes.ToArray(),
                DefaultSortFields = features.DefaultSortFields.ToArray(),
                MaxPageSize = features.MaxPageSize,
                MediaTypes = features.MediaTypes.ToArray(),
                SupportsSortOrderToggle = features.SupportsSortOrderToggle,
                SupportsLatestMedia = supportsLatest,
                SupportsContentDownloading = features.SupportsContentDownloading,
                AutoRefreshLevels = features.AutoRefreshLevels
            };
        }

        private Guid GetInternalChannelId(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);

            return _libraryManager.GetNewItemId("Channel " + name, typeof(Channel));
        }

        /// <inheritdoc />
        public async Task<QueryResult<BaseItemDto>> GetLatestChannelItems(InternalItemsQuery query, CancellationToken cancellationToken)
        {
            var internalResult = await GetLatestChannelItemsInternal(query, cancellationToken).ConfigureAwait(false);

            var items = internalResult.Items;
            var totalRecordCount = internalResult.TotalRecordCount;

            var returnItems = _dtoService.GetBaseItemDtos(items, query.DtoOptions, query.User);

            var result = new QueryResult<BaseItemDto>(
                query.StartIndex,
                totalRecordCount,
                returnItems);

            return result;
        }

        /// <inheritdoc />
        public async Task<QueryResult<BaseItem>> GetLatestChannelItemsInternal(InternalItemsQuery query, CancellationToken cancellationToken)
        {
            var channels = GetAllChannels().Where(i => i is ISupportsLatestMedia).ToArray();

            if (query.ChannelIds.Count > 0)
            {
                // Avoid implicitly captured closure
                var ids = query.ChannelIds;
                channels = channels
                    .Where(i => ids.Contains(GetInternalChannelId(i.Name)))
                    .ToArray();
            }

            if (channels.Length == 0)
            {
                return new QueryResult<BaseItem>();
            }

            var refreshedIds = new HashSet<Guid>();
            foreach (var channel in channels)
            {
                var refreshed = await RefreshLatestChannelItems(channel, cancellationToken).ConfigureAwait(false);
                refreshedIds.UnionWith(refreshed.Select(i => i.Id));
            }

            if (query.ItemIds.Length > 0)
            {
                refreshedIds.IntersectWith(query.ItemIds);
            }

            // An empty Id filter means *all* items to the repository. Never issue it
            // for an empty latest page (or a disjoint caller-supplied Id filter).
            if (refreshedIds.Count == 0)
            {
                return new QueryResult<BaseItem>();
            }

            query.ItemIds = refreshedIds.ToArray();
            query.IsFolder = false;

            // hack for trailers, figure out a better way later
            var sortByPremiereDate = channels.Length == 1 && channels[0].GetType().Name.Contains("Trailer", StringComparison.Ordinal);

            if (sortByPremiereDate)
            {
                query.OrderBy = new[]
                {
                    (ItemSortBy.PremiereDate, SortOrder.Descending),
                    (ItemSortBy.ProductionYear, SortOrder.Descending),
                    (ItemSortBy.DateCreated, SortOrder.Descending)
                };
            }
            else
            {
                query.OrderBy = new[]
                {
                    (ItemSortBy.DateCreated, SortOrder.Descending)
                };
            }

            return _libraryManager.GetItemsResult(query);
        }

        private async Task<IReadOnlyList<BaseItem>> RefreshLatestChannelItems(IChannel channel, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (channel is not ISupportsLatestMedia latest)
            {
                return Array.Empty<BaseItem>();
            }

            var internalChannel = GetChannel(GetInternalChannelId(channel.Name))
                ?? await GetChannel(channel, cancellationToken).ConfigureAwait(false);

            // Latest media is a non-authoritative projection, not a folder snapshot.
            // Do not share the authoritative folder cache, prune, or expand folders.
            var items = await latest.GetLatestMedia(new ChannelLatestMediaSearch(), cancellationToken).ConfigureAwait(false);
            var refreshed = new List<BaseItem>();
            using (await _refreshPool.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var info in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    refreshed.Add(await GetChannelItemEntityAsync(
                        info,
                        channel,
                        internalChannel.Id,
                        internalChannel,
                        authoritativeParent: false,
                        forceUpdateParam: false,
                        forceProbe: false,
                        cancellationToken).ConfigureAwait(false));
                }
            }

            return refreshed;
        }

        /// <inheritdoc />
        public async Task<QueryResult<BaseItem>> GetChannelItemsInternal(InternalItemsQuery query, IProgress<double> progress, CancellationToken cancellationToken)
        {
            // Get the internal channel entity
            var channel = GetChannel(query.ChannelIds[0]);

            // Find the corresponding channel provider plugin
            var channelProvider = GetChannelProvider(channel);

            var parentItem = query.ParentId.IsEmpty()
                ? channel
                : _libraryManager.GetItemById(query.ParentId);

            var fetched = await GetChannelItems(
                channelProvider,
                query.User,
                parentItem is Channel ? null : parentItem.ExternalId,
                null,
                false,
                cancellationToken)
                .ConfigureAwait(false);

            if (query.ParentId.IsEmpty())
            {
                query.Parent = channel;
            }

            query.ChannelIds = Array.Empty<Guid>();

            // Not yet sure why this is causing a problem
            query.GroupByPresentationUniqueKey = false;

            if (channelProvider is IChannelCatalogue)
            {
                return await GetChannelProjectionItems(query, channelProvider, channel, parentItem, fetched, cancellationToken).ConfigureAwait(false);
            }

            using var refreshLock = await _refreshPool.LockAsync(cancellationToken).ConfigureAwait(false);

            // Legacy contract: a fresh GetChannelItems response is the authoritative folder snapshot.
            if (!fetched.FromCache)
            {
                var items = fetched.Result.Items;
                var internalItems = await PersistChannelItems(items, channelProvider, channel.Id, parentItem, authoritativeParent: true, cancellationToken).ConfigureAwait(false);
                RemoveAbsentChildren(query, internalItems, parentItem, cancellationToken);
            }

            return _libraryManager.GetItemsResult(query);
        }

        /// <summary>
        /// Browse for an <see cref="IChannelCatalogue"/> channel: the (possibly user-filtered)
        /// GetChannelItems response is a non-authoritative projection. Its items are upserted on
        /// a cache miss (never re-parented away from an existing canonical parent), nothing is
        /// ever deleted, and the result is restricted to exactly the projected ids on both a
        /// cache miss and a cache hit, so canonical-only records never leak into browse.
        /// </summary>
        private async Task<QueryResult<BaseItem>> GetChannelProjectionItems(
            InternalItemsQuery query,
            IChannel channelProvider,
            Channel channel,
            BaseItem parentItem,
            (ChannelItemResult Result, bool FromCache) fetched,
            CancellationToken cancellationToken)
        {
            var items = fetched.Result.Items ?? new List<ChannelItemInfo>();
            Guid[] projectedIds;
            if (fetched.FromCache)
            {
                // Ids are a pure function of (external id, channel, entity type): no I/O, no writes.
                projectedIds = items.Select(info => GetChannelItemId(info, channelProvider.Name)).ToArray();
            }
            else
            {
                using var refreshLock = await _refreshPool.LockAsync(cancellationToken).ConfigureAwait(false);
                projectedIds = await PersistChannelItems(items, channelProvider, channel.Id, parentItem, authoritativeParent: false, cancellationToken).ConfigureAwait(false);
            }

            var ids = projectedIds.ToHashSet();
            if (query.ItemIds.Length > 0)
            {
                ids.IntersectWith(query.ItemIds);
            }

            // An empty Id filter means *all* items to the repository: never issue it.
            if (ids.Count == 0)
            {
                return new QueryResult<BaseItem>(query.StartIndex, 0, Array.Empty<BaseItem>());
            }

            // The projected ids already scope the result to this channel folder's view. A
            // projected item keeps its canonical parent (e.g. a flattened episode under its
            // season), so the parent restriction is replaced by the id restriction.
            query.ItemIds = ids.ToArray();
            query.Parent = null;
            query.Recursive = false;

            return _libraryManager.GetItemsResult(query);
        }

        /// <inheritdoc />
        public async Task<ChannelCatalogueSyncResult> SyncChannelCatalogueAsync(
            Guid channelId,
            Guid folderId,
            bool recursive,
            CancellationToken cancellationToken)
        {
            var channel = _libraryManager.GetItemById(channelId) as Channel
                ?? throw new InvalidOperationException($"Channel BaseItem {channelId} not found or wrong type");
            var provider = GetChannelProvider(channel);
            if (provider is not IChannelCatalogue catalogue)
            {
                throw new InvalidOperationException($"Channel {channel.Name} does not implement {nameof(IChannelCatalogue)}");
            }

            BaseItem root = channel;
            if (!folderId.IsEmpty() && !folderId.Equals(channel.Id))
            {
                root = _libraryManager.GetItemById(folderId);
                if (root is not Folder || !root.ChannelId.Equals(channel.Id))
                {
                    throw new InvalidOperationException($"Folder {folderId} is not a persisted folder of channel {channel.Name}");
                }
            }

            // Removals are applied after the whole walk against every id the walk persisted, so
            // an item that merely moved between synced folders (or that a browse projection
            // persisted under a provisional parent before its canonical home was synced) is
            // re-homed with its stable id and user data instead of being deleted and recreated.
            var result = new ChannelCatalogueSyncResult();
            var seen = new HashSet<Guid>();
            var synced = new List<BaseItem>();
            var pending = new Queue<BaseItem>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = pending.Dequeue();
                var snapshot = await catalogue.GetCatalogueItems(
                    new InternalChannelItemQuery
                    {
                        UserId = Guid.Empty,
                        FolderId = folder is Channel ? null : folder.ExternalId
                    },
                    cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Channel returned a null result from GetCatalogueItems");
                var infos = snapshot.Items ?? new List<ChannelItemInfo>();

                using (await _refreshPool.LockAsync(cancellationToken).ConfigureAwait(false))
                {
                    var ids = await PersistChannelItems(infos, provider, channel.Id, folder, authoritativeParent: true, cancellationToken).ConfigureAwait(false);
                    seen.UnionWith(ids);
                    synced.Add(folder);
                    result.Items += ids.Length;
                    result.Folders++;

                    if (recursive)
                    {
                        for (var i = 0; i < infos.Count; i++)
                        {
                            if (infos[i].Type == ChannelItemType.Folder && _libraryManager.GetItemById(ids[i]) is Folder child)
                            {
                                pending.Enqueue(child);
                            }
                        }
                    }
                }
            }

            using (await _refreshPool.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var folder in synced)
                {
                    // A folder removed earlier in this pass took its descendants with it.
                    if (folder is not Channel && _libraryManager.GetItemById(folder.Id) is null)
                    {
                        continue;
                    }

                    var childQuery = new InternalItemsQuery { Parent = folder, GroupByPresentationUniqueKey = false };
                    result.Removed += RemoveAbsentChildren(childQuery, seen, folder, cancellationToken);
                }
            }

            _logger.LogInformation(
                "Synced canonical catalogue of channel {Channel}: {Folders} folders, {Items} items, {Removed} removed",
                channel.Name,
                result.Folders,
                result.Items,
                result.Removed);
            return result;
        }

        private async Task<Guid[]> PersistChannelItems(
            IReadOnlyList<ChannelItemInfo> items,
            IChannel channelProvider,
            Guid internalChannelId,
            BaseItem parentItem,
            bool authoritativeParent,
            CancellationToken cancellationToken)
        {
            var ids = new Guid[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                ids[i] = (await GetChannelItemEntityAsync(
                    items[i],
                    channelProvider,
                    internalChannelId,
                    parentItem,
                    authoritativeParent,
                    forceUpdateParam: false,
                    forceProbe: false,
                    cancellationToken).ConfigureAwait(false)).Id;
            }

            return ids;
        }

        private int RemoveAbsentChildren(InternalItemsQuery childQuery, IReadOnlyCollection<Guid> keep, BaseItem parentItem, CancellationToken cancellationToken)
        {
            var deadIds = _libraryManager.GetItemIds(childQuery).Except(keep).ToArray();
            var removed = 0;
            foreach (var deadId in deadIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var deadItem = _libraryManager.GetItemById(deadId);
                if (deadItem is not null)
                {
                    _libraryManager.DeleteItem(
                        deadItem,
                        new DeleteOptions
                        {
                            DeleteFileLocation = false,
                            DeleteFromExternalProvider = false
                        },
                        parentItem,
                        false);
                    removed++;
                }
            }

            return removed;
        }

        /// <inheritdoc />
        public async Task<QueryResult<BaseItemDto>> GetChannelItems(InternalItemsQuery query, CancellationToken cancellationToken)
        {
            var internalResult = await GetChannelItemsInternal(query, new Progress<double>(), cancellationToken).ConfigureAwait(false);

            var returnItems = _dtoService.GetBaseItemDtos(internalResult.Items, query.DtoOptions, query.User);

            var result = new QueryResult<BaseItemDto>(
                query.StartIndex,
                internalResult.TotalRecordCount,
                returnItems);

            return result;
        }

        private async Task<(ChannelItemResult Result, bool FromCache)> GetChannelItems(
            IChannel channel,
            User user,
            string externalFolderId,
            ChannelItemSortField? sortField,
            bool sortDescending,
            CancellationToken cancellationToken)
        {
            var userId = user?.Id.ToString("N", CultureInfo.InvariantCulture);

            var cacheLength = CacheLength;
            var cachePath = GetChannelDataCachePath(channel, userId, externalFolderId, sortField, sortDescending);

            var cached = await TryReadCachedResponse(cachePath, cacheLength, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                return (cached, true);
            }

            using (await _resourcePool.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                cached = await TryReadCachedResponse(cachePath, cacheLength, cancellationToken).ConfigureAwait(false);
                if (cached is not null)
                {
                    return (cached, true);
                }

                var query = new InternalChannelItemQuery
                {
                    UserId = user?.Id ?? Guid.Empty,
                    SortBy = sortField,
                    SortDescending = sortDescending,
                    FolderId = externalFolderId
                };

                var result = await channel.GetChannelItems(query, cancellationToken).ConfigureAwait(false);

                if (result is null)
                {
                    throw new InvalidOperationException("Channel returned a null result from GetChannelItems");
                }

                await CacheResponse(result, cachePath).ConfigureAwait(false);

                return (result, false);
            }
        }

        private async Task<ChannelItemResult> TryReadCachedResponse(string cachePath, TimeSpan cacheLength, CancellationToken cancellationToken)
        {
            try
            {
                if (_fileSystem.GetLastWriteTimeUtc(cachePath).Add(cacheLength) > DateTime.UtcNow)
                {
                    var jsonStream = AsyncFile.OpenRead(cachePath);
                    await using (jsonStream.ConfigureAwait(false))
                    {
                        return await JsonSerializer
                            .DeserializeAsync<ChannelItemResult>(jsonStream, _jsonOptions, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (IOException)
            {
            }

            return null;
        }

        private async Task CacheResponse(ChannelItemResult result, string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));

                var createStream = AsyncFile.Create(path);
                await using (createStream.ConfigureAwait(false))
                {
                    await JsonSerializer.SerializeAsync(createStream, result, _jsonOptions).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error writing to channel cache file: {Path}", path);
            }
        }

        private string GetChannelDataCachePath(
            IChannel channel,
            string userId,
            string externalFolderId,
            ChannelItemSortField? sortField,
            bool sortDescending)
        {
            var channelId = GetInternalChannelId(channel.Name).ToString("N", CultureInfo.InvariantCulture);

            var userCacheKey = string.Empty;

            if (channel is IHasCacheKey hasCacheKey)
            {
                userCacheKey = hasCacheKey.GetCacheKey(userId) ?? string.Empty;
            }
            else if (channel is IChannelCatalogue)
            {
                // A catalogue channel's browse is a (possibly user-filtered) projection:
                // never serve one user's cached projection to another.
                userCacheKey = userId ?? string.Empty;
            }

            var filename = string.IsNullOrEmpty(externalFolderId) ? "root" : externalFolderId.GetMD5().ToString("N", CultureInfo.InvariantCulture);
            filename += userCacheKey;

            var version = ((channel.DataVersion ?? string.Empty) + "2").GetMD5().ToString("N", CultureInfo.InvariantCulture);

            if (sortField.HasValue)
            {
                filename += "-sortField-" + sortField.Value;
            }

            if (sortDescending)
            {
                filename += "-sortDescending";
            }

            filename = filename.GetMD5().ToString("N", CultureInfo.InvariantCulture);

            return Path.Combine(
                _config.ApplicationPaths.CachePath,
                "channels",
                channelId,
                version,
                filename + ".json");
        }

        private static string GetIdToHash(string externalId, string channelName)
        {
            // Increment this as needed to force new downloads
            // Incorporate Name because it's being used to convert channel entity to provider
            return externalId + (channelName ?? string.Empty) + "16";
        }

        /// <summary>
        /// The persisted entity type of a channel item. Together with <see cref="GetIdToHash"/>
        /// it fully determines the item's stable BaseItem id.
        /// </summary>
        private static Type GetChannelItemType(ChannelItemInfo info)
        {
            if (info.Type == ChannelItemType.Folder)
            {
                return info.FolderType switch
                {
                    ChannelFolderType.MusicAlbum => typeof(MusicAlbum),
                    ChannelFolderType.MusicArtist => typeof(MusicArtist),
                    ChannelFolderType.PhotoAlbum => typeof(PhotoAlbum),
                    ChannelFolderType.Series => typeof(Series),
                    ChannelFolderType.Season => typeof(Season),
                    _ => typeof(Folder)
                };
            }

            if (info.MediaType == ChannelMediaType.Audio)
            {
                return info.ContentType == ChannelMediaContentType.Podcast ? typeof(AudioBook) : typeof(Audio);
            }

            return info.ContentType switch
            {
                ChannelMediaContentType.Episode => typeof(Episode),
                ChannelMediaContentType.Movie => typeof(Movie),
                var x when x == ChannelMediaContentType.Trailer || info.ExtraType == ExtraType.Trailer => typeof(Trailer),
                _ => typeof(Video)
            };
        }

        private Guid GetChannelItemId(ChannelItemInfo info, string channelName)
            => _libraryManager.GetNewItemId(GetIdToHash(info.Id, channelName), GetChannelItemType(info));

        private BaseItem GetItemById(ChannelItemInfo info, string channelName, out bool isNew)
        {
            var type = GetChannelItemType(info);
            var id = GetChannelItemId(info, channelName);

            BaseItem item = null;

            try
            {
                item = _libraryManager.GetItemById(id);
                if (item is not null && !type.IsInstanceOfType(item))
                {
                    item = null;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving channel item from database");
            }

            if (item is null)
            {
                item = (BaseItem)Activator.CreateInstance(type);
                isNew = true;
            }
            else
            {
                isNew = false;
            }

            item.Id = id;
            return item;
        }

        private async Task<BaseItem> GetChannelItemEntityAsync(ChannelItemInfo info, IChannel channelProvider, Guid internalChannelId, BaseItem parentFolder, bool authoritativeParent, bool forceUpdateParam, bool forceProbe, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parentFolderId = parentFolder.Id;

            BaseItem item;
            bool isNew;
            bool forceUpdate = forceUpdateParam;

            item = GetItemById(info, channelProvider.Name, out isNew);

            // Latest, IChannelItemRefreshManager and IChannelCatalogue browse projections are
            // non-authoritative. Keep the live parent (including the channel root); a partial or
            // user-filtered response cannot move an episode out of its season, a canonical root
            // title into a browsed folder, or invent a new hierarchy by enumeration.
            if (!isNew && !authoritativeParent && !item.ParentId.IsEmpty()
                && _libraryManager.GetItemById(item.ParentId) is Folder existingParent
                && existingParent.ChannelId.Equals(internalChannelId))
            {
                parentFolder = existingParent;
                parentFolderId = existingParent.Id;
            }

            var enableMediaProbe = channelProvider is ISupportsMediaProbe;

            if (info.IsLiveStream)
            {
                item.RunTimeTicks = null;
            }
            else if (isNew || !enableMediaProbe || forceProbe)
            {
                item.RunTimeTicks = info.RunTimeTicks;
            }

            if (isNew)
            {
                item.Name = info.Name;
                item.Genres = info.Genres.ToArray();
                item.Studios = info.Studios.ToArray();
                item.CommunityRating = info.CommunityRating;
                item.Overview = info.Overview;
                item.IndexNumber = info.IndexNumber;
                item.ParentIndexNumber = info.ParentIndexNumber;
                item.PremiereDate = info.PremiereDate;
                item.ProductionYear = info.ProductionYear;
                item.ProviderIds = info.ProviderIds;
                item.OfficialRating = info.OfficialRating;
                item.DateCreated = info.DateCreated ?? DateTime.UtcNow;
                item.Tags = info.Tags.ToArray();
                item.OriginalTitle = info.OriginalTitle;
            }
            else if (forceUpdateParam)
            {
                item.Name = info.Name;
                item.Genres = info.Genres.ToArray();
                item.Studios = info.Studios.ToArray();
                item.CommunityRating = info.CommunityRating;
                item.Overview = info.Overview;
                item.IndexNumber = info.IndexNumber;
                item.ParentIndexNumber = info.ParentIndexNumber;
                item.PremiereDate = info.PremiereDate;
                item.ProductionYear = info.ProductionYear;
                item.ProviderIds = info.ProviderIds;
                item.OfficialRating = info.OfficialRating;
                item.Tags = info.Tags.ToArray();
                item.OriginalTitle = info.OriginalTitle;
                forceUpdate = true;
            }
            else if (info.Type == ChannelItemType.Folder && info.FolderType == ChannelFolderType.Container)
            {
                // At least update names of container folders
                if (item.Name != info.Name)
                {
                    item.Name = info.Name;
                    forceUpdate = true;
                }
            }

            if (item is IHasArtist hasArtists)
            {
                hasArtists.Artists = info.Artists.ToArray();
            }

            if (item is IHasAlbumArtist hasAlbumArtists)
            {
                hasAlbumArtists.AlbumArtists = info.AlbumArtists.ToArray();
            }

            if (item is Trailer trailer)
            {
                if (!info.TrailerTypes.SequenceEqual(trailer.TrailerTypes))
                {
                    _logger.LogDebug("Forcing update due to TrailerTypes {0}", item.Name);
                    forceUpdate = true;
                }

                trailer.TrailerTypes = info.TrailerTypes.ToArray();
            }

            if (info.DateModified > item.DateModified)
            {
                item.DateModified = info.DateModified;
                _logger.LogDebug("Forcing update due to DateModified {0}", item.Name);
                forceUpdate = true;
            }

            if (!internalChannelId.Equals(item.ChannelId))
            {
                forceUpdate = true;
                _logger.LogDebug("Forcing update due to ChannelId {0}", item.Name);
            }

            item.ChannelId = internalChannelId;

            if (!item.ParentId.Equals(parentFolderId))
            {
                forceUpdate = true;
                _logger.LogDebug("Forcing update due to parent folder Id {0}", item.Name);
            }

            item.ParentId = parentFolderId;

            if (item is IHasSeries hasSeries)
            {
                if (!string.Equals(hasSeries.SeriesName, info.SeriesName, StringComparison.OrdinalIgnoreCase))
                {
                    forceUpdate = true;
                    _logger.LogDebug("Forcing update due to SeriesName {0}", item.Name);
                }

                hasSeries.SeriesName = info.SeriesName;
            }

            if (!string.Equals(item.ExternalId, info.Id, StringComparison.OrdinalIgnoreCase))
            {
                forceUpdate = true;
                _logger.LogDebug("Forcing update due to ExternalId {0}", item.Name);
            }

            item.ExternalId = info.Id;

            if (item is Audio channelAudioItem)
            {
                channelAudioItem.ExtraType = info.ExtraType;

                var mediaSource = info.MediaSources.FirstOrDefault();
                item.Path = mediaSource?.Path;
            }

            if (item is Video channelVideoItem)
            {
                channelVideoItem.ExtraType = info.ExtraType;

                var mediaSource = info.MediaSources.FirstOrDefault();
                item.Path = mediaSource?.Path;
            }

            if (!string.IsNullOrEmpty(info.ImageUrl) && !item.HasImage(ImageType.Primary))
            {
                item.SetImagePath(ImageType.Primary, info.ImageUrl);
                _logger.LogDebug("Forcing update due to ImageUrl {0}", item.Name);
                forceUpdate = true;
            }

            if (!info.IsLiveStream)
            {
                if (item.Tags.Contains("livestream", StringComparison.OrdinalIgnoreCase))
                {
                    item.Tags = item.Tags.Except(new[] { "livestream" }, StringComparer.OrdinalIgnoreCase).ToArray();
                    _logger.LogDebug("Forcing update due to Tags {0}", item.Name);
                    forceUpdate = true;
                }
            }
            else
            {
                if (!item.Tags.Contains("livestream", StringComparison.OrdinalIgnoreCase))
                {
                    item.Tags = [..item.Tags, "livestream"];
                    _logger.LogDebug("Forcing update due to Tags {0}", item.Name);
                    forceUpdate = true;
                }
            }

            // Catalogue channels: fill missing hierarchy identity keys now rather than only in
            // the queued metadata refresh. User-scoped queries (search, browse) group by
            // PresentationUniqueKey, so with a null key every not-yet-refreshed catalogue title
            // collapses into one group. Existing keys are never overwritten (refresh owns them).
            if (channelProvider is IChannelCatalogue)
            {
                forceUpdate |= FillMissingIdentityKeys(item);
            }

            item.OnMetadataChanged();

            if (isNew)
            {
                _libraryManager.CreateItem(item, parentFolder);

                if (info.People is not null && info.People.Count > 0)
                {
                    await _libraryManager.UpdatePeopleAsync(item, info.People, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (forceUpdate)
            {
                await item.UpdateToRepositoryAsync(ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
            }

            if ((isNew || forceUpdate) && info.Type == ChannelItemType.Media)
            {
                if (enableMediaProbe && !info.IsLiveStream && item.HasPathProtocol)
                {
                    await SaveMediaSources(item, new List<MediaSourceInfo>()).ConfigureAwait(false);
                }
                else
                {
                    await SaveMediaSources(item, info.MediaSources).ConfigureAwait(false);
                }
            }

            if (isNew || forceUpdate || forceProbe || item.DateLastRefreshed == DateTime.MinValue)
            {
                var refreshOptions = new MetadataRefreshOptions(new DirectoryService(_fileSystem));
                if (forceProbe)
                {
                    refreshOptions.EnableRemoteContentProbe = true;
                    refreshOptions.MetadataRefreshMode = MetadataRefreshMode.FullRefresh;
                }

                _providerManager.QueueRefresh(item.Id, refreshOptions, RefreshPriority.Normal);
            }

            return item;
        }

        private static bool FillMissingIdentityKeys(BaseItem item)
        {
            var changed = false;
            if (item is Episode episode)
            {
                if (episode.SeriesId.IsEmpty() && !episode.FindSeriesId().IsEmpty())
                {
                    episode.SeriesId = episode.FindSeriesId();
                    changed = true;
                }

                if (episode.SeasonId.IsEmpty() && !episode.FindSeasonId().IsEmpty())
                {
                    episode.SeasonId = episode.FindSeasonId();
                    changed = true;
                }
            }
            else if (item is Season season && season.SeriesId.IsEmpty() && !season.FindSeriesId().IsEmpty())
            {
                season.SeriesId = season.FindSeriesId();
                changed = true;
            }

            if (item is IHasSeries hasSeries && string.IsNullOrEmpty(hasSeries.SeriesPresentationUniqueKey))
            {
                var seriesKey = hasSeries.FindSeriesPresentationUniqueKey();
                if (!string.IsNullOrEmpty(seriesKey))
                {
                    hasSeries.SeriesPresentationUniqueKey = seriesKey;
                    changed = true;
                }
            }

            if (string.IsNullOrEmpty(item.PresentationUniqueKey))
            {
                item.PresentationUniqueKey = item.CreatePresentationUniqueKey();
                changed = true;
            }

            return changed;
        }

        /// <inheritdoc />
        public async Task RefreshChannelItemAsync(
            Guid channelId,
            string channelItemExternalId,
            ChannelItemRefreshOptions options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(channelItemExternalId);
            cancellationToken.ThrowIfCancellationRequested();
            options ??= new ChannelItemRefreshOptions();

            var channelEntity = _libraryManager.GetItemById(channelId) as Channel
                ?? throw new InvalidOperationException(
                    $"Channel BaseItem {channelId} not found or wrong type");

            var provider = GetChannelProvider(channelEntity)
                ?? throw new InvalidOperationException(
                    $"No IChannel provider registered for channel {channelId}");

            // Resolve the fresh ChannelItemInfo. Prefer targeted lookup if
            // the channel implements IChannelItemRefresh; otherwise page
            // GetChannelItems at the root.
            ChannelItemInfo info = null;
            if (provider is IChannelItemRefresh targeted)
            {
                info = await targeted.GetChannelItemAsync(
                    channelItemExternalId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var query = new InternalChannelItemQuery
                {
                    FolderId = null,
                    StartIndex = 0,
                    Limit = int.MaxValue,
                };
                var result = await provider.GetChannelItems(query, cancellationToken)
                    .ConfigureAwait(false);
                if (result?.Items is { } items)
                {
                    foreach (var candidate in items)
                    {
                        if (string.Equals(candidate.Id, channelItemExternalId, StringComparison.Ordinal))
                        {
                            info = candidate;
                            break;
                        }
                    }
                }
            }

            if (info is null)
            {
                _logger.LogDebug(
                    "RefreshChannelItemAsync: channel {ChannelId} no longer surfaces item {ExternalId}; nothing to refresh",
                    channelId,
                    channelItemExternalId);
                return;
            }

            using var refreshLock = await _refreshPool.LockAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (options.ForceUpdate || options.ForceProbe)
            {
                await GetChannelItemEntityAsync(
                    info,
                    provider,
                    channelId,
                    channelEntity,
                    authoritativeParent: false,
                    forceUpdateParam: options.ForceUpdate,
                    forceProbe: options.ForceProbe,
                    cancellationToken).ConfigureAwait(false);
            }

            if (options.InvalidateMediaInfoCache)
            {
                // GetChannelItemMediaSourcesInternal caches keyed on
                // item.ExternalId. ExternalId equals the
                // ChannelItemInfo.Id we have in hand.
                _memoryCache.Remove(channelItemExternalId);
            }
        }

        internal IChannel GetChannelProvider(Channel channel)
        {
            ArgumentNullException.ThrowIfNull(channel);

            var result = GetAllChannels()
                .FirstOrDefault(i => GetInternalChannelId(i.Name).Equals(channel.ChannelId) || string.Equals(i.Name, channel.Name, StringComparison.OrdinalIgnoreCase));

            if (result is null)
            {
                throw new ResourceNotFoundException("No channel provider found for channel " + channel.Name);
            }

            return result;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases unmanaged and optionally managed resources.
        /// </summary>
        /// <param name="disposing"><c>true</c> to release both managed and unmanaged resources; <c>false</c> to release only unmanaged resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                _resourcePool?.Dispose();
                _refreshPool.Dispose();
            }

            _disposed = true;
        }
    }
}
