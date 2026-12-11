using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Models.UserDtos;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Server.Integration.Tests.Controllers;

/// <summary>
/// Owned in-process Jellyfin HTTP server (real SQLite library DB, LibraryManager, search engine,
/// ChannelManager, REST controllers and authentication). Only the content plugin is synthetic.
/// Exercises the opt-in <see cref="IChannelCatalogue"/> contract: canonical catalogue persistence
/// is separate from the user-facing browse projection. No deployed server is contacted.
/// </summary>
public sealed class ChannelCatalogueProjectionServerTests
{
    private const string Term = "Zephyr";

    [Fact]
    public async Task UnknownTitles_AreSearchVisible_ButAbsentFromFilteredBrowse_OnCacheMissAndRepeatedCacheHits()
    {
        await using var rig = await Rig.StartAsync(new CatalogueChannel("Catalogue rig A"));
        var a = rig.Admin;
        var sync = await rig.SyncAsync(Guid.Empty, recursive: true);
        Assert.Equal(0, sync.Removed);

        // Every canonical title is a real, persisted, globally searchable BaseItem.
        var hints = await rig.SearchHintIds(a);
        var missing = CatalogueChannel.AllTitles.Where(e => !hints.Contains(rig.Id(e))).ToArray();
        Assert.True(missing.Length == 0, "not search-visible: " + string.Join(",", missing.Select(m =>
        {
            var r = rig.Repository.RetrieveItem(rig.Id(m));
            return r is null ? m + "=null" : $"{m}={r.GetType().Name}/{r.Name}/virt={r.IsVirtualItem}/parent={r.ParentId}/top={r.GetTopParent()?.Id}/lt={r.LocationType}";
        })));

        var itemSearch = await rig.ItemSearchIds(a);
        Assert.Contains(rig.Id("m-dormant"), itemSearch);
        Assert.Contains(rig.Id("dust"), itemSearch);
        Assert.Contains(rig.Id("dust-e1"), itemSearch);

        // Cache miss, then repeated cache hits: browse is exactly the playable projection.
        var expected = rig.Ids("m-play", "m-hide", "orbit", "orbit-e1");
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(expected, await rig.BrowseIds(a, Guid.Empty));
        }

        Assert.Equal(1, rig.Channel.BrowseCalls(a, null));

        // A canonical warmup between cache hits must not leak the canonical set into cached browse.
        await rig.SyncAsync(Guid.Empty, recursive: true);
        Assert.Equal(expected, await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(1, rig.Channel.BrowseCalls(a, null));
        foreach (var dormant in new[] { "m-dormant", "dust", "dust-s1", "dust-e1", "orbit-e2" })
        {
            Assert.NotNull(rig.Repository.RetrieveItem(rig.Id(dormant)));
        }
    }

    [Fact]
    public async Task PerUserFilter_ChangingAViewNeverDeletesAnotherUsersCatalogueRecords()
    {
        await using var rig = await Rig.StartAsync(new CatalogueChannel("Catalogue rig B"));
        await rig.SyncAsync(Guid.Empty, recursive: true);
        var a = rig.Admin;
        var b = await rig.CreateUserAsync("viewer-b");
        rig.Channel.Hide(b, "m-hide");
        var hideId = rig.Id("m-hide");
        var playId = rig.Id("m-play");

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(rig.Ids("m-play", "orbit", "orbit-e1"), await rig.BrowseIds(b, Guid.Empty));
            Assert.Equal(rig.Ids("m-play", "m-hide", "orbit", "orbit-e1"), await rig.BrowseIds(a, Guid.Empty));
        }

        Assert.Equal(1, rig.Channel.BrowseCalls(a, null));
        Assert.Equal(1, rig.Channel.BrowseCalls(b, null));
        Assert.IsType<Movie>(rig.Repository.RetrieveItem(hideId));
        Assert.Contains(hideId, await rig.SearchHintIds(a));

        // B changes its view (cache invalidated by DataVersion): now hides m-play, not m-hide.
        rig.Channel.Unhide(b, "m-hide");
        rig.Channel.Hide(b, "m-play");
        rig.Channel.BumpVersion();
        Assert.Equal(rig.Ids("m-hide", "orbit", "orbit-e1"), await rig.BrowseIds(b, Guid.Empty));
        Assert.Equal(2, rig.Channel.BrowseCalls(b, null));
        Assert.IsType<Movie>(rig.Repository.RetrieveItem(playId));
        Assert.Equal(rig.Ids("m-play", "m-hide", "orbit", "orbit-e1"), await rig.BrowseIds(a, Guid.Empty));
        Assert.Contains(playId, await rig.SearchHintIds(a));
        using var detail = await rig.Client.GetAsync($"/Users/{a}/Items/{playId}");
        detail.EnsureSuccessStatusCode();

        // Hiding everything from B still deletes nothing.
        foreach (var title in CatalogueChannel.RootPlayable)
        {
            rig.Channel.Hide(b, title);
        }

        rig.Channel.BumpVersion();
        Assert.Empty(await rig.BrowseIds(b, Guid.Empty));
        foreach (var external in CatalogueChannel.AllTitles)
        {
            Assert.NotNull(rig.Repository.RetrieveItem(rig.Id(external)));
        }
    }

    [Fact]
    public async Task ColdAndInvalidatedCache_RebuildProjectionWithoutDeletion_AndCanonicalWarmupKeepsStableIds()
    {
        await using var rig = await Rig.StartAsync(new CatalogueChannel("Catalogue rig C"));
        var a = rig.Admin;
        var expected = rig.Ids("m-play", "m-hide", "orbit", "orbit-e1");

        // Cold start: browse before any canonical warmup. Projection items are persisted
        // provisionally; nothing canonical-only exists yet.
        Assert.Equal(expected, await rig.BrowseIds(a, Guid.Empty));
        var provisionalEpisode = rig.Repository.RetrieveItem(rig.Id("orbit-e1"));
        Assert.NotNull(provisionalEpisode);
        Assert.Null(rig.Repository.RetrieveItem(rig.Id("m-dormant")));
        var user = rig.Users.GetUserById(a)!;
        var data = rig.UserData.GetUserData(user, provisionalEpisode)!;
        data.PlaybackPositionTicks = 4242;
        data.PlayCount = 2;
        rig.UserData.SaveUserData(user, provisionalEpisode, data, UserDataSaveReason.PlaybackProgress, CancellationToken.None);

        // Canonical warmup: the provisional root episode is re-homed under its season with the
        // same id and user data, not deleted and recreated.
        var sync = await rig.SyncAsync(Guid.Empty, recursive: true);
        Assert.Equal(0, sync.Removed);
        var homed = Assert.IsType<Episode>(rig.Repository.RetrieveItem(rig.Id("orbit-e1")));
        Assert.Equal(rig.Id("orbit-s1"), homed.ParentId);
        var homedData = rig.UserData.GetUserData(user, homed)!;
        Assert.Equal(4242, homedData.PlaybackPositionTicks);
        Assert.Equal(2, homedData.PlayCount);
        Assert.Contains(rig.Id("m-dormant"), await rig.SearchHintIds(a));

        // Invalidated (DataVersion) cache and deleted (cold) cache both re-ask the channel,
        // return the same projection and delete nothing.
        rig.Channel.BumpVersion();
        Assert.Equal(expected, await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(2, rig.Channel.BrowseCalls(a, null));
        Directory.Delete(rig.ChannelCachePath, recursive: true);
        Assert.Equal(expected, await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(expected, await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(3, rig.Channel.BrowseCalls(a, null));
        foreach (var external in CatalogueChannel.AllTitles)
        {
            Assert.NotNull(rig.Repository.RetrieveItem(rig.Id(external)));
        }

        Assert.Equal(rig.Id("orbit-s1"), rig.Repository.RetrieveItem(rig.Id("orbit-e1"))!.ParentId);

        // A non-recursive root warmup must not remove the (already canonical) episode tree.
        var second = await rig.SyncAsync(Guid.Empty, recursive: false);
        Assert.Equal(1, second.Folders);
        Assert.Equal(0, second.Removed);
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id("orbit-e2")));
    }

    [Fact]
    public async Task SeriesSeasonEpisodeHierarchy_IsCanonical_AndFolderBrowseIsFiltered()
    {
        await using var rig = await Rig.StartAsync(new CatalogueChannel("Catalogue rig D"));
        var a = rig.Admin;
        await rig.SyncAsync(Guid.Empty, recursive: true);
        var channelId = rig.ChannelId;
        Assert.Equal(channelId, Assert.IsType<Series>(rig.Repository.RetrieveItem(rig.Id("orbit"))).ParentId);
        Assert.Equal(channelId, Assert.IsType<Series>(rig.Repository.RetrieveItem(rig.Id("dust"))).ParentId);
        Assert.Equal(rig.Id("orbit"), Assert.IsType<Season>(rig.Repository.RetrieveItem(rig.Id("orbit-s1"))).ParentId);
        Assert.Equal(rig.Id("dust"), Assert.IsType<Season>(rig.Repository.RetrieveItem(rig.Id("dust-s1"))).ParentId);
        foreach (var (episode, season) in new[] { ("orbit-e1", "orbit-s1"), ("orbit-e2", "orbit-s1"), ("dust-e1", "dust-s1") })
        {
            Assert.Equal(rig.Id(season), Assert.IsType<Episode>(rig.Repository.RetrieveItem(rig.Id(episode))).ParentId);
            var live = Assert.IsType<Episode>(rig.Library.GetItemById(rig.Id(episode)));
            Assert.Equal(rig.Id(season), live.Season!.Id);
            Assert.Equal(rig.Id(season.Split('-')[0]), live.Series!.Id);
        }

        // Series and season folders browse to their playable projection, cached and uncached.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(rig.Ids("orbit-s1"), await rig.BrowseIds(a, rig.Id("orbit")));
            Assert.Equal(rig.Ids("orbit-e1"), await rig.BrowseIds(a, rig.Id("orbit-s1")));
            Assert.Equal(rig.Ids("m-play", "m-hide", "orbit", "orbit-e1"), await rig.BrowseIds(a, Guid.Empty));
        }

        Assert.Equal(1, rig.Channel.BrowseCalls(a, "orbit"));
        Assert.Equal(1, rig.Channel.BrowseCalls(a, "orbit-s1"));
        Assert.Empty(await rig.BrowseIds(a, rig.Id("dust")));

        // The flattened root projection and the season projection did not move the episode.
        Assert.Equal(rig.Id("orbit-s1"), rig.Repository.RetrieveItem(rig.Id("orbit-e1"))!.ParentId);
        Assert.Equal(rig.Id("orbit-s1"), rig.Repository.RetrieveItem(rig.Id("orbit-e2"))!.ParentId);
        using var detail = await rig.Client.GetAsync($"/Users/{a}/Items/{rig.Id("orbit-e2")}");
        detail.EnsureSuccessStatusCode();
        var dto = await detail.Content.ReadFromJsonAsync<BaseItemDto>(JsonDefaults.Options);
        Assert.Equal(BaseItemKind.Episode, dto!.Type);
        Assert.Equal(rig.Id("orbit-s1"), dto.ParentId);

        // Static media sources (incl. RequiresOpening) of a playable movie/episode are preserved.
        var channels = rig.Services.GetRequiredService<IChannelManager>();
        foreach (var playable in new[] { "m-play", "orbit-e1" })
        {
            var source = Assert.Single(channels.GetStaticMediaSources(rig.Library.GetItemById(rig.Id(playable))!, CancellationToken.None));
            Assert.True(source.RequiresOpening);
            Assert.Equal("https://media.example.com/" + playable, source.Path);
        }

        // Folder-scoped canonical sync of a single series.
        var folderSync = await rig.SyncAsync(rig.Id("orbit"), recursive: false);
        Assert.Equal(1, folderSync.Folders);
        Assert.Equal(1, folderSync.Items);
        Assert.Equal(0, folderSync.Removed);
    }

    [Fact]
    public async Task TrueCanonicalRemoval_IsDeliberate_RemovesRecordsSearchAndCachedBrowse()
    {
        await using var rig = await Rig.StartAsync(new CatalogueChannel("Catalogue rig E"));
        var a = rig.Admin;
        await rig.SyncAsync(Guid.Empty, recursive: true);
        Assert.Equal(rig.Ids("m-play", "m-hide", "orbit", "orbit-e1"), await rig.BrowseIds(a, Guid.Empty));

        // Projection omission is not removal: a browse of nothing deletes nothing.
        rig.Channel.BrowseEmpty = true;
        rig.Channel.BumpVersion();
        Assert.Empty(await rig.BrowseIds(a, Guid.Empty));
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id("m-play")));
        rig.Channel.BrowseEmpty = false;
        rig.Channel.BumpVersion();
        Assert.Equal(rig.Ids("m-play", "m-hide", "orbit", "orbit-e1"), await rig.BrowseIds(a, Guid.Empty));

        // Genuine removal from the canonical snapshot: a dormant movie, a dormant episode and a
        // whole dormant series (taking its season/episode with it), plus a playable movie whose
        // stale cached projection must not resurrect it.
        rig.Channel.Remove("m-dormant", "orbit-e2", "dust", "m-hide");
        var sync = await rig.SyncAsync(Guid.Empty, recursive: true);
        Assert.Equal(4, sync.Removed);
        foreach (var gone in new[] { "m-dormant", "orbit-e2", "dust", "dust-s1", "dust-e1", "m-hide" })
        {
            Assert.Null(rig.Repository.RetrieveItem(rig.Id(gone)));
        }

        var hints = await rig.SearchHintIds(a);
        Assert.DoesNotContain(rig.Id("m-dormant"), hints);
        Assert.DoesNotContain(rig.Id("dust"), hints);
        Assert.DoesNotContain(rig.Id("dust-e1"), hints);
        Assert.Contains(rig.Id("m-play"), hints);

        // The cached projection still names m-hide, but a removed record never reappears.
        Assert.Equal(rig.Ids("m-play", "orbit", "orbit-e1"), await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(3, rig.Channel.BrowseCalls(a, null));
        foreach (var kept in new[] { "m-play", "orbit", "orbit-s1", "orbit-e1" })
        {
            Assert.NotNull(rig.Repository.RetrieveItem(rig.Id(kept)));
        }
    }

    [Fact]
    public async Task NonOptingInChannel_RetainsLegacyAuthoritativeBrowseSemantics()
    {
        var legacy = new LegacyChannel("Legacy rig");
        await using var rig = await Rig.StartAsync(legacy);
        var a = rig.Admin;
        Assert.Equal(rig.Ids("l-1", "l-2"), await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(rig.Ids("l-1", "l-2"), await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(1, legacy.Calls);

        // A fresh response is still an authoritative snapshot: absent children are deleted.
        legacy.Items = new[] { "l-1" };
        legacy.Version = "2";
        Assert.Equal(rig.Ids("l-1"), await rig.BrowseIds(a, Guid.Empty));
        Assert.Null(rig.Repository.RetrieveItem(rig.Id("l-2")));
        Assert.Equal(2, legacy.Calls);

        // And a cache hit still serves the persisted children of the folder.
        var extra = new Movie { Id = rig.Id("l-3"), Name = "l-3", ExternalId = "l-3", ChannelId = rig.ChannelId, ParentId = rig.ChannelId };
        rig.Library.CreateItem(extra, rig.Library.GetItemById(rig.ChannelId));
        Assert.Equal(rig.Ids("l-1", "l-3"), await rig.BrowseIds(a, Guid.Empty));
        Assert.Equal(2, legacy.Calls);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.SyncAsync(Guid.Empty, recursive: true));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly JellyfinApplicationFactory _factory;
        private readonly WebApplicationFactory<Startup> _server;

        private Rig(JellyfinApplicationFactory factory, WebApplicationFactory<Startup> server, IChannel channel)
        {
            _factory = factory;
            _server = server;
            Provider = channel;
            Client = server.CreateClient();
        }

        public IChannel Provider { get; }

        public CatalogueChannel Channel => (CatalogueChannel)Provider;

        public HttpClient Client { get; }

        public IServiceProvider Services => _server.Services;

        public ILibraryManager Library => Services.GetRequiredService<ILibraryManager>();

        public IItemRepository Repository => Services.GetRequiredService<IItemRepository>();

        public IUserManager Users => Services.GetRequiredService<IUserManager>();

        public IUserDataManager UserData => Services.GetRequiredService<IUserDataManager>();

        public Guid Admin { get; private set; }

        public Guid ChannelId { get; private set; }

        public string ChannelCachePath => Path.Combine(
            Services.GetRequiredService<IApplicationPaths>().CachePath,
            "channels",
            ChannelId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));

        public static async Task<Rig> StartAsync(IChannel channel)
        {
            var factory = new JellyfinApplicationFactory();
            var server = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(channel)));
            var rig = new Rig(factory, server, channel);
            rig.Client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(rig.Client));
            rig.Admin = (await AuthHelper.GetUserDtoAsync(rig.Client)).Id;

            // The real channel REST listing materialises the Channel BaseItem.
            using var response = await rig.Client.GetAsync($"/Channels?userId={rig.Admin}");
            response.EnsureSuccessStatusCode();
            var channels = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            rig.ChannelId = Assert.Single(channels!.Items, c => c.Name == channel.Name).Id;
            return rig;
        }

        public Guid Id(string external)
        {
            var type = external switch
            {
                _ when external.StartsWith("m-", StringComparison.Ordinal) || external.StartsWith("l-", StringComparison.Ordinal) => typeof(Movie),
                _ when external.Contains("-e", StringComparison.Ordinal) => typeof(Episode),
                _ when external.Contains("-s", StringComparison.Ordinal) => typeof(Season),
                _ => typeof(Series)
            };
            return Library.GetNewItemId(external + Provider.Name + "16", type);
        }

        public Guid[] Ids(params string[] externals) => externals.Select(Id).Order().ToArray();

        public async Task<Guid> CreateUserAsync(string name)
        {
            using var response = await Client.PostAsJsonAsync("/Users/New", new CreateUserByName { Name = name, Password = "rig" }, JsonDefaults.Options);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<UserDto>(JsonDefaults.Options))!.Id;
        }

        public async Task<Guid[]> BrowseIds(Guid userId, Guid folderId)
        {
            var folder = folderId.Equals(Guid.Empty) ? string.Empty : $"&folderId={folderId}";
            using var response = await Client.GetAsync($"/Channels/{ChannelId}/Items?userId={userId}{folder}");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            Assert.NotNull(result);
            Assert.Equal(result.Items.Count, result.TotalRecordCount);
            return result.Items.Select(i => i.Id).Order().ToArray();
        }

        public async Task<HashSet<Guid>> SearchHintIds(Guid userId)
        {
            using var response = await Client.GetAsync($"/Search/Hints?userId={userId}&searchTerm={Term}&limit=200");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<SearchHintResult>(JsonDefaults.Options);
            return result!.SearchHints.Select(h => h.Id).ToHashSet();
        }

        public async Task<HashSet<Guid>> ItemSearchIds(Guid userId)
        {
            using var response = await Client.GetAsync($"/Items?userId={userId}&searchTerm={Term}&recursive=true&limit=200");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            return result!.Items.Select(i => i.Id).ToHashSet();
        }

        public Task<ChannelCatalogueSyncResult> SyncAsync(Guid folderId, bool recursive)
            => Services.GetRequiredService<IChannelCatalogueSyncManager>()
                .SyncChannelCatalogueAsync(ChannelId, folderId, recursive, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _server.DisposeAsync();
            await _factory.DisposeAsync();
        }
    }

    /// <summary>
    /// Synthetic opt-in catalogue channel. Canonical: three root movies (playable, dormant,
    /// playable), a partly playable series "orbit" (s1: e1 playable, e2 dormant) and a fully
    /// dormant series "dust". Browse (GetChannelItems) is the playable projection minus the
    /// requesting user's hidden set, flattening the latest playable episode at the root.
    /// </summary>
    private sealed class CatalogueChannel : IChannel, IChannelCatalogue
    {
        public static readonly string[] AllTitles = { "m-play", "m-dormant", "m-hide", "orbit", "orbit-s1", "orbit-e1", "orbit-e2", "dust", "dust-s1", "dust-e1" };
        public static readonly string[] RootPlayable = { "m-play", "m-hide", "orbit", "orbit-e1" };

        private static readonly HashSet<string> _playable = new(StringComparer.Ordinal) { "m-play", "m-hide", "orbit", "orbit-s1", "orbit-e1" };
        private readonly ConcurrentDictionary<string, int> _browseCalls = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, HashSet<string>> _hidden = new();
        private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
        private int _version = 1;

        public CatalogueChannel(string name) => Name = name;

        public string Name { get; }

        public string Description => "Synthetic catalogue rig";

        public string DataVersion => _version.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public string HomePageUrl => string.Empty;

        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

        public bool BrowseEmpty { get; set; }

        public void BumpVersion() => Interlocked.Increment(ref _version);

        public void Hide(Guid user, string id) => _hidden.GetOrAdd(user, _ => new HashSet<string>()).Add(id);

        public void Unhide(Guid user, string id) => _hidden.GetOrAdd(user, _ => new HashSet<string>()).Remove(id);

        public void Remove(params string[] ids) => _removed.UnionWith(ids);

        public int BrowseCalls(Guid user, string? folder) => _browseCalls.GetValueOrDefault(user + "|" + folder);

        public InternalChannelFeatures GetChannelFeatures() => new();

        public bool IsEnabledFor(string userId) => true;

        public Task<ChannelItemResult> GetCatalogueItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            Assert.Equal(Guid.Empty, query.UserId);
            return Task.FromResult(Result(Children(query.FolderId)));
        }

        public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            _browseCalls.AddOrUpdate(query.UserId + "|" + query.FolderId, 1, (_, n) => n + 1);
            if (BrowseEmpty)
            {
                return Task.FromResult(Result(Array.Empty<string>()));
            }

            var hidden = _hidden.GetValueOrDefault(query.UserId) ?? new HashSet<string>();
            var ids = string.IsNullOrEmpty(query.FolderId)
                ? RootPlayable
                : Children(query.FolderId).Where(_playable.Contains);
            return Task.FromResult(Result(ids.Where(id => !hidden.Contains(id))));
        }

        public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
            => Task.FromResult(new DynamicImageResponse { HasImage = false });

        public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

        private static IEnumerable<string> Canonical(string? folder) => folder switch
        {
            null or "" => new[] { "m-play", "m-dormant", "m-hide", "orbit", "dust" },
            "orbit" => new[] { "orbit-s1" },
            "orbit-s1" => new[] { "orbit-e1", "orbit-e2" },
            "dust" => new[] { "dust-s1" },
            "dust-s1" => new[] { "dust-e1" },
            _ => Array.Empty<string>()
        };

        private IEnumerable<string> Children(string? folder) => Canonical(folder).Where(id => !_removed.Contains(id));

        private static ChannelItemResult Result(IEnumerable<string> ids)
        {
            var items = ids.Select(Info).ToList();
            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        private static ChannelItemInfo Info(string id)
        {
            var info = new ChannelItemInfo { Id = id, Name = Term + " " + id, DateCreated = DateTime.UtcNow };
            if (id.StartsWith("m-", StringComparison.Ordinal))
            {
                info.Type = ChannelItemType.Media;
                info.MediaType = ChannelMediaType.Video;
                info.ContentType = ChannelMediaContentType.Movie;
            }
            else if (id.Contains("-e", StringComparison.Ordinal))
            {
                info.Type = ChannelItemType.Media;
                info.MediaType = ChannelMediaType.Video;
                info.ContentType = ChannelMediaContentType.Episode;
                info.SeriesName = Term + " " + id.Split('-')[0];
                info.ParentIndexNumber = 1;
                info.IndexNumber = id[^1] - '0';
            }
            else
            {
                info.Type = ChannelItemType.Folder;
                info.FolderType = id.Contains("-s", StringComparison.Ordinal) ? ChannelFolderType.Season : ChannelFolderType.Series;
                info.IndexNumber = id.Contains("-s", StringComparison.Ordinal) ? 1 : null;
            }

            if (info.Type == ChannelItemType.Media && _playable.Contains(id))
            {
                info.MediaSources = new List<MediaSourceInfo>
                {
                    new() { Id = new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(id))).ToString("N", System.Globalization.CultureInfo.InvariantCulture), Path = "https://media.example.com/" + id, Protocol = MediaProtocol.Http, RequiresOpening = true, IsRemote = true }
                };
            }

            return info;
        }
    }

    /// <summary>A plain channel that does not opt in to <see cref="IChannelCatalogue"/>.</summary>
    private sealed class LegacyChannel : IChannel
    {
        public LegacyChannel(string name) => Name = name;

        public string Name { get; }

        public string Description => "Synthetic legacy rig";

        public string Version { get; set; } = "1";

        public string DataVersion => Version;

        public string HomePageUrl => string.Empty;

        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

        public string[] Items { get; set; } = { "l-1", "l-2" };

        public int Calls { get; private set; }

        public InternalChannelFeatures GetChannelFeatures() => new();

        public bool IsEnabledFor(string userId) => true;

        public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            Calls++;
            var items = Items.Select(id => new ChannelItemInfo
            {
                Id = id,
                Name = id,
                Type = ChannelItemType.Media,
                MediaType = ChannelMediaType.Video,
                ContentType = ChannelMediaContentType.Movie
            }).ToList();
            return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
        }

        public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
            => Task.FromResult(new DynamicImageResponse { HasImage = false });

        public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();
    }
}
