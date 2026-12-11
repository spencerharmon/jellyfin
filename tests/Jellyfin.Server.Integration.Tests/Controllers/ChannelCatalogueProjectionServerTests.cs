using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Models.UserDtos;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Server.Integration.Tests.Controllers;

/// <summary>
/// Canonical channel catalogue vs. per-user browse projection, on an owned in-process
/// Jellyfin server (real HTTP pipeline, authentication, SQLite library DB, ChannelManager,
/// scheduled tasks and search). Only the content channel is synthetic and owned by this
/// test; no deployed endpoint, credential or site identifier is used.
/// </summary>
public sealed class ChannelCatalogueProjectionServerTests
{
    private const string Term = "Quillback";

    [Fact]
    public async Task UnknownTitlesSearchableWhileBrowseFilteredOnCacheMissHitAndInvalidation()
    {
        var channel = SyntheticCatalogueChannel.Create("Projection rig A");
        await using var rig = await Rig.StartAsync(channel);
        var channelId = rig.ChannelId;

        // Without a canonical warmup, nothing dormant is persisted: search cannot see it.
        Assert.Empty(await rig.SearchHintIds(rig.Client, Term));

        // Canonical warmup through the real scheduled task (root level) ...
        await rig.RunChannelRefreshTask();
        Assert.True(channel.CanonicalCalls >= 1);
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id<Movie>("movie-dormant")));
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id<Series>("series-b")));

        // ... then a recursive canonical sync for the deeper hierarchy.
        var sync = rig.Services.GetRequiredService<IChannelCatalogueSyncManager>();
        var synced = await sync.SyncCanonicalCatalogueAsync(channelId, null, recursive: true);
        Assert.Equal(0, synced.ItemsRemoved);
        Assert.Equal(1 + 2 + 2, synced.FoldersSynced); // root, two series, two seasons
        var canonicalIds = channel.AllCanonical().Select(rig.IdOf).ToHashSet();
        Assert.Equal(canonicalIds.Order(), rig.PersistedChannelItemIds().Order());

        // Cache miss: only the playable projection.
        var expectedRoot = new[] { rig.Id<Movie>("movie-play"), rig.Id<Series>("series-a") }.Order().ToArray();
        Assert.Equal(expectedRoot, (await rig.BrowseIds(rig.Client, null)).Order());
        Assert.Equal(1, channel.BrowseCalls(null));

        // Repeated cache hits: provider not consulted, still filtered, nothing deleted.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(expectedRoot, (await rig.BrowseIds(rig.Client, null)).Order());
            Assert.Equal(canonicalIds.Order(), rig.PersistedChannelItemIds().Order());
        }

        Assert.Equal(1, channel.BrowseCalls(null));

        // The unknown titles (dormant movie, all-dormant series and dormant episode) are
        // natively searchable via both search entrypoints, and absent from browse.
        var dormant = new[]
        {
            rig.Id<Movie>("movie-dormant"), rig.Id<Series>("series-b"), rig.Id<Episode>("ep-a2"), rig.Id<Episode>("ep-b1")
        };
        var hints = await rig.SearchHintIds(rig.Client, Term);
        var items = await rig.SearchItemIds(rig.Client, Term);
        foreach (var id in dormant)
        {
            Assert.Contains(id, hints);
            Assert.Contains(id, items);
        }

        // Series -> season -> episode hierarchy through the folder browse, projected per level.
        var seriesA = rig.Id<Series>("series-a");
        var seasonA = rig.Id<Season>("season-a1");
        Assert.Equal(new[] { seasonA }, await rig.BrowseIds(rig.Client, seriesA));
        Assert.Equal(new[] { rig.Id<Episode>("ep-a1") }, await rig.BrowseIds(rig.Client, seasonA));
        var seasonCalls = channel.BrowseCalls("season-a1");
        Assert.True(seasonCalls >= 1);
        // Repeat (cache hit) at the season level keeps the filter without a provider call.
        Assert.Equal(new[] { rig.Id<Episode>("ep-a1") }, await rig.BrowseIds(rig.Client, seasonA));
        Assert.Equal(seasonCalls, channel.BrowseCalls("season-a1"));
        // Folder browse through the generic Items API reaches the same projection.
        Assert.Equal(new[] { rig.Id<Episode>("ep-a1") }, await rig.ItemsApiChildIds(rig.Client, seasonA));
        foreach (var external in new[] { "ep-a1", "ep-a2" })
        {
            var episode = Assert.IsType<Episode>(rig.Repository.RetrieveItem(rig.Id<Episode>(external)));
            Assert.Equal(seasonA, episode.ParentId);
            var dto = await rig.GetDto(rig.Client, episode.Id);
            Assert.Equal(seasonA, dto.SeasonId);
            Assert.Equal(seriesA, dto.SeriesId);
            Assert.Equal(channelId, dto.ChannelId);
        }

        // Cold / invalidated cache: the provider is consulted again; the new projection
        // (dormant movie becomes playable, a flattened episode appears at root) is honoured
        // without deleting or re-homing anything.
        rig.InvalidateChannelCache();
        channel.Playable.Add("movie-dormant");
        channel.Playable.Remove("movie-play");
        channel.FlattenAtRoot.Add("ep-a1");
        var reprojected = new[] { rig.Id<Movie>("movie-dormant"), rig.Id<Series>("series-a"), rig.Id<Episode>("ep-a1") }.Order().ToArray();
        Assert.Equal(reprojected, (await rig.BrowseIds(rig.Client, null)).Order());
        Assert.Equal(2, channel.BrowseCalls(null));
        Assert.Equal(reprojected, (await rig.BrowseIds(rig.Client, null)).Order());
        Assert.Equal(2, channel.BrowseCalls(null));
        Assert.Equal(canonicalIds.Order(), rig.PersistedChannelItemIds().Order());
        Assert.Equal(seasonA, rig.Repository.RetrieveItem(rig.Id<Episode>("ep-a1"))!.ParentId);
        Assert.Contains(rig.Id<Movie>("movie-play"), await rig.SearchHintIds(rig.Client, Term));
    }

    [Fact]
    public async Task PerUserFilteringNeverDeletesAnotherUsersCatalogueRecords()
    {
        var channel = SyntheticCatalogueChannel.Create("Projection rig B");
        await using var rig = await Rig.StartAsync(channel);
        var sync = rig.Services.GetRequiredService<IChannelCatalogueSyncManager>();
        await sync.SyncCanonicalCatalogueAsync(rig.ChannelId, null, recursive: true);
        var canonicalIds = channel.AllCanonical().Select(rig.IdOf).ToHashSet();

        var (secondClient, secondUserId) = await rig.CreateSecondUser();
        var firstUser = rig.Users.GetUserById(rig.UserId)!;
        var moviePlay = rig.Library.GetItemById(rig.Id<Movie>("movie-play"))!;
        var data = rig.UserData.GetUserData(firstUser, moviePlay)!;
        data.IsFavorite = true;
        data.PlayCount = 7;
        rig.UserData.SaveUserData(firstUser, moviePlay, data, UserDataSaveReason.UpdateUserRating, CancellationToken.None);

        // The second user hides everything playable at the root.
        channel.HiddenFor(secondUserId).UnionWith(new[] { "movie-play", "ep-a1" });
        var firstRoot = new[] { rig.Id<Movie>("movie-play"), rig.Id<Series>("series-a") }.Order().ToArray();
        for (var round = 0; round < 2; round++)
        {
            // Interleave both users, cache miss then cache hit, in both orders.
            Assert.Empty(await rig.BrowseIds(secondClient, null));
            Assert.Equal(firstRoot, (await rig.BrowseIds(rig.Client, null)).Order());
            Assert.Empty(await rig.BrowseIds(secondClient, null));
            Assert.Equal(canonicalIds.Order(), rig.PersistedChannelItemIds().Order());
        }

        // Each user's projection was fetched once (per-user cache), never shared.
        Assert.Equal(2, channel.BrowseCalls(null));

        // Changing a view never deletes its BaseItem or other users' data.
        Assert.NotNull(rig.Repository.RetrieveItem(moviePlay.Id));
        var survivor = rig.UserData.GetUserData(firstUser, rig.Library.GetItemById(moviePlay.Id)!)!;
        Assert.True(survivor.IsFavorite);
        Assert.Equal(7, survivor.PlayCount);
        Assert.Contains(moviePlay.Id, await rig.SearchHintIds(secondClient, Term));

        // The second user un-hides after invalidation: same stable ids come back.
        rig.InvalidateChannelCache();
        channel.HiddenFor(secondUserId).Clear();
        Assert.Equal(firstRoot, (await rig.BrowseIds(secondClient, null)).Order());
        Assert.Equal(canonicalIds.Order(), rig.PersistedChannelItemIds().Order());
    }

    [Fact]
    public async Task CanonicalRemovalIsDeliberateAndScopedToSyncedSnapshots()
    {
        var channel = SyntheticCatalogueChannel.Create("Projection rig C");
        await using var rig = await Rig.StartAsync(channel);
        var sync = rig.Services.GetRequiredService<IChannelCatalogueSyncManager>();
        await sync.SyncCanonicalCatalogueAsync(rig.ChannelId, null, recursive: true);
        Assert.NotEmpty(await rig.BrowseIds(rig.Client, null));

        // A title leaves the canonical catalogue; browse (miss or hit) never removes it.
        channel.RemoveCanonical("movie-dormant");
        channel.RemoveCanonical("ep-a2");
        rig.InvalidateChannelCache();
        await rig.BrowseIds(rig.Client, null);
        await rig.BrowseIds(rig.Client, rig.Id<Season>("season-a1"));
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id<Movie>("movie-dormant")));
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id<Episode>("ep-a2")));

        // A root-only canonical sync removes what the root snapshot no longer lists, and
        // leaves records under unsynced folders untouched.
        var rootOnly = await sync.SyncCanonicalCatalogueAsync(rig.ChannelId, null, recursive: false);
        Assert.Equal(1, rootOnly.ItemsRemoved);
        Assert.Null(rig.Repository.RetrieveItem(rig.Id<Movie>("movie-dormant")));
        Assert.NotNull(rig.Repository.RetrieveItem(rig.Id<Episode>("ep-a2")));

        // A targeted canonical sync of the season handles the episode removal deliberately.
        var season = await sync.SyncCanonicalCatalogueAsync(rig.ChannelId, "season-a1", recursive: false);
        Assert.Equal(1, season.ItemsRemoved);
        Assert.Null(rig.Repository.RetrieveItem(rig.Id<Episode>("ep-a2")));
        Assert.DoesNotContain(rig.Id<Movie>("movie-dormant"), await rig.SearchHintIds(rig.Client, Term));
        Assert.DoesNotContain(rig.Id<Episode>("ep-a2"), await rig.SearchHintIds(rig.Client, Term));

        // Everything still canonical keeps its id and hierarchy.
        var canonicalIds = channel.AllCanonical().Select(rig.IdOf).ToHashSet();
        Assert.Equal(canonicalIds.Order(), rig.PersistedChannelItemIds().Order());
        Assert.Equal(rig.Id<Season>("season-a1"), rig.Repository.RetrieveItem(rig.Id<Episode>("ep-a1"))!.ParentId);
    }

    [Fact]
    public async Task NonOptInChannelKeepsAuthoritativeFolderSemantics()
    {
        var legacy = new LegacyChannel("Projection rig legacy");
        await using var rig = await Rig.StartAsync(legacy);
        Assert.Equal(new[] { "a", "b", "c" }.Select(x => rig.Id<Movie>(x)).Order(), (await rig.BrowseIds(rig.Client, null)).Order());

        // Cache hit returns the persisted children without consulting the provider.
        legacy.Items.RemoveAll(i => i.Id == "b");
        Assert.Equal(3, (await rig.BrowseIds(rig.Client, null)).Count);
        Assert.Equal(1, legacy.Calls);

        // Cache miss: the folder response is authoritative and the absent member is pruned.
        rig.InvalidateChannelCache();
        Assert.Equal(new[] { "a", "c" }.Select(x => rig.Id<Movie>(x)).Order(), (await rig.BrowseIds(rig.Client, null)).Order());
        Assert.Equal(2, legacy.Calls);
        Assert.Null(rig.Repository.RetrieveItem(rig.Id<Movie>("b")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Services.GetRequiredService<IChannelCatalogueSyncManager>().SyncCanonicalCatalogueAsync(rig.ChannelId, null, false));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly JellyfinApplicationFactory _factory;
        private readonly WebApplicationFactory<Startup> _server;
        private readonly string _channelName;

        private Rig(JellyfinApplicationFactory factory, WebApplicationFactory<Startup> server, HttpClient client, string channelName)
        {
            _factory = factory;
            _server = server;
            Client = client;
            _channelName = channelName;
        }

        public HttpClient Client { get; }

        public IServiceProvider Services => _server.Services;

        public ILibraryManager Library => Services.GetRequiredService<ILibraryManager>();

        public IItemRepository Repository => Services.GetRequiredService<IItemRepository>();

        public IUserManager Users => Services.GetRequiredService<IUserManager>();

        public IUserDataManager UserData => Services.GetRequiredService<IUserDataManager>();

        public Guid UserId { get; private set; }

        public Guid ChannelId { get; private set; }

        public static async Task<Rig> StartAsync(IChannel channel)
        {
            var factory = new JellyfinApplicationFactory();
            var server = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(channel)));
            var client = server.CreateClient();
            client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));
            var rig = new Rig(factory, server, client, channel.Name);
            rig.UserId = (await AuthHelper.GetUserDtoAsync(client)).Id;

            // The channel entity is created by the real server when channels are listed.
            using var channels = await client.GetAsync("/Channels");
            channels.EnsureSuccessStatusCode();
            var list = await channels.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            rig.ChannelId = Assert.Single(list!.Items).Id;
            Assert.Equal(rig.Library.GetNewItemId("Channel " + channel.Name, typeof(Channel)), rig.ChannelId);
            return rig;
        }

        public Guid Id<T>(string external) => Library.GetNewItemId(external + _channelName + "16", typeof(T));

        public Guid IdOf(ChannelItemInfo info) => info.Type == ChannelItemType.Folder
            ? (info.FolderType == ChannelFolderType.Series ? Id<Series>(info.Id) : Id<Season>(info.Id))
            : (info.ContentType == ChannelMediaContentType.Movie ? Id<Movie>(info.Id) : Id<Episode>(info.Id));

        public IReadOnlyList<Guid> PersistedChannelItemIds()
            => Library.GetItemIds(new InternalItemsQuery { ChannelIds = new[] { ChannelId }, ExcludeItemIds = new[] { ChannelId } });

        public void InvalidateChannelCache()
        {
            var dir = Path.Combine(Services.GetRequiredService<IServerConfigurationManager>().ApplicationPaths.CachePath, "channels");
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }

        public async Task<List<Guid>> BrowseIds(HttpClient client, Guid? folderId)
        {
            var url = $"/Channels/{ChannelId}/Items" + (folderId.HasValue ? $"?folderId={folderId}" : string.Empty);
            using var response = await client.GetAsync(url);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            Assert.NotNull(result);
            Assert.Equal(result.Items.Count, result.TotalRecordCount);
            return result.Items.Select(i => i.Id).ToList();
        }

        public async Task<List<Guid>> ItemsApiChildIds(HttpClient client, Guid parentId)
        {
            using var response = await client.GetAsync($"/Items?parentId={parentId}");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            return result!.Items.Select(i => i.Id).ToList();
        }

        public async Task<List<Guid>> SearchHintIds(HttpClient client, string term)
        {
            using var response = await client.GetAsync($"/Search/Hints?searchTerm={term}");
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("SearchHints").EnumerateArray().Select(h => Guid.Parse(h.GetProperty("Id").GetString()!)).ToList();
        }

        public async Task<List<Guid>> SearchItemIds(HttpClient client, string term)
        {
            using var response = await client.GetAsync($"/Items?searchTerm={term}&recursive=true");
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            return result!.Items.Select(i => i.Id).ToList();
        }

        public async Task<BaseItemDto> GetDto(HttpClient client, Guid id)
        {
            using var response = await client.GetAsync($"/Items/{id}");
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<BaseItemDto>(JsonDefaults.Options))!;
        }

        public async Task RunChannelRefreshTask()
        {
            using var tasks = await Client.GetAsync("/ScheduledTasks");
            tasks.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await tasks.Content.ReadAsStringAsync());
            var taskId = doc.RootElement.EnumerateArray()
                .Single(t => t.GetProperty("Key").GetString() == "RefreshInternetChannels")
                .GetProperty("Id").GetString();
            using var start = await Client.PostAsync($"/ScheduledTasks/Running/{taskId}", null);
            Assert.Equal(HttpStatusCode.NoContent, start.StatusCode);
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (true)
            {
                await Task.Delay(100);
                using var poll = await Client.GetAsync($"/ScheduledTasks/{taskId}");
                poll.EnsureSuccessStatusCode();
                using var state = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
                if (state.RootElement.GetProperty("State").GetString() == "Idle"
                    && state.RootElement.TryGetProperty("LastExecutionResult", out var last)
                    && last.ValueKind == JsonValueKind.Object)
                {
                    Assert.Equal("Completed", last.GetProperty("Status").GetString());
                    return;
                }

                Assert.True(DateTime.UtcNow < deadline, "channel refresh task did not complete");
            }
        }

        public async Task<(HttpClient Client, Guid UserId)> CreateSecondUser()
        {
            using var created = await Client.PostAsJsonAsync("/Users/New", new CreateUserByName { Name = "second", Password = "second-pw" }, JsonDefaults.Options);
            created.EnsureSuccessStatusCode();
            var user = (await created.Content.ReadFromJsonAsync<UserDto>(JsonDefaults.Options))!;
            var client = _server.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Users/AuthenticateByName");
            const string Header = "MediaBrowser Client=\"Jellyfin.Server%20Integration%20Tests\", DeviceId=\"second-device\", Device=\"Second\", Version=\"10.8.0\"";
            request.Headers.TryAddWithoutValidation(AuthHelper.AuthHeaderName, Header);
            request.Content = JsonContent.Create(new AuthenticateUserByName { Username = "second", Pw = "second-pw" }, options: JsonDefaults.Options);
            using var auth = await client.SendAsync(request);
            auth.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await auth.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, Header + $", Token={doc.RootElement.GetProperty("AccessToken").GetString()}");
            return (client, user.Id);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _server.DisposeAsync();
            await _factory.DisposeAsync();
        }
    }

    /// <summary>
    /// Owned synthetic catalogue: a canonical tree (movies, series/season/episodes) with a
    /// separate per-user playable projection used for browse.
    /// </summary>
    private sealed class SyntheticCatalogueChannel : IChannel, ISupportsCanonicalCatalogue
    {
        private readonly ConcurrentDictionary<string, int> _browseCalls = new();
        private readonly ConcurrentDictionary<string, HashSet<string>> _hidden = new();
        private int _canonicalCalls;

        private SyntheticCatalogueChannel(string name) => Name = name;

        public string Name { get; }

        public string Description => "owned synthetic catalogue";

        public string DataVersion => "1";

        public string HomePageUrl => "https://example.com/";

        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

        public Dictionary<string, List<ChannelItemInfo>> Tree { get; } = new();

        public HashSet<string> Playable { get; } = new() { "movie-play", "ep-a1" };

        public HashSet<string> FlattenAtRoot { get; } = new();

        public int CanonicalCalls => _canonicalCalls;

        public static SyntheticCatalogueChannel Create(string name)
        {
            var c = new SyntheticCatalogueChannel(name);
            c.Tree[string.Empty] = new() { Movie("movie-play"), Movie("movie-dormant"), Series("series-a"), Series("series-b") };
            c.Tree["series-a"] = new() { Season("season-a1", "series-a") };
            c.Tree["series-b"] = new() { Season("season-b1", "series-b") };
            c.Tree["season-a1"] = new() { Episode("ep-a1", "series-a", 1), Episode("ep-a2", "series-a", 2) };
            c.Tree["season-b1"] = new() { Episode("ep-b1", "series-b", 1) };
            return c;
        }

        public int BrowseCalls(string? folder) => _browseCalls.GetValueOrDefault(folder ?? string.Empty);

        public HashSet<string> HiddenFor(Guid userId) => _hidden.GetOrAdd(userId.ToString("N"), _ => new HashSet<string>());

        public IEnumerable<ChannelItemInfo> AllCanonical() => Tree.Values.SelectMany(v => v);

        public void RemoveCanonical(string id)
        {
            foreach (var list in Tree.Values)
            {
                list.RemoveAll(i => i.Id == id);
            }
        }

        public InternalChannelFeatures GetChannelFeatures() => new();

        public bool IsEnabledFor(string userId) => true;

        public Task<ChannelItemResult> GetCanonicalChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            Assert.True(query.UserId.Equals(Guid.Empty));
            Interlocked.Increment(ref _canonicalCalls);
            var items = Tree.GetValueOrDefault(query.FolderId ?? string.Empty) ?? new List<ChannelItemInfo>();
            return Task.FromResult(new ChannelItemResult { Items = items.ToList(), TotalRecordCount = items.Count });
        }

        public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            var folder = query.FolderId ?? string.Empty;
            _browseCalls.AddOrUpdate(folder, 1, (_, n) => n + 1);
            var hidden = HiddenFor(query.UserId);
            var items = (Tree.GetValueOrDefault(folder) ?? new List<ChannelItemInfo>())
                .Where(i => Visible(i, hidden))
                .ToList();
            if (folder.Length == 0)
            {
                items.AddRange(AllCanonical().Where(i => FlattenAtRoot.Contains(i.Id) && Visible(i, hidden)));
            }

            return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
        }

        public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
            => Task.FromResult(new DynamicImageResponse { HasImage = false });

        public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

        private bool Visible(ChannelItemInfo item, HashSet<string> hidden)
            => item.Type == ChannelItemType.Folder
                ? (Tree.GetValueOrDefault(item.Id) ?? new List<ChannelItemInfo>()).Any(c => Visible(c, hidden))
                : Playable.Contains(item.Id) && !hidden.Contains(item.Id);

        private static ChannelItemInfo Movie(string id) => new()
        {
            Id = id,
            Name = $"{Term} movie {id}",
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Movie,
        };

        private static ChannelItemInfo Series(string id) => new()
        {
            Id = id,
            Name = $"{Term} series {id}",
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Series,
        };

        private static ChannelItemInfo Season(string id, string series) => new()
        {
            Id = id,
            Name = "Season 1",
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Season,
            SeriesName = $"{Term} series {series}",
            IndexNumber = 1,
        };

        private static ChannelItemInfo Episode(string id, string series, int index) => new()
        {
            Id = id,
            Name = $"{Term} episode {id}",
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Episode,
            SeriesName = $"{Term} series {series}",
            ParentIndexNumber = 1,
            IndexNumber = index,
        };
    }

    /// <summary>A channel that does not opt in: each folder response stays authoritative.</summary>
    private sealed class LegacyChannel : IChannel
    {
        private int _calls;

        public LegacyChannel(string name) => Name = name;

        public string Name { get; }

        public string Description => "legacy";

        public string DataVersion => "1";

        public string HomePageUrl => "https://example.com/";

        public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

        public List<ChannelItemInfo> Items { get; } = new[] { "a", "b", "c" }
            .Select(id => new ChannelItemInfo { Id = id, Name = "legacy " + id, Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video, ContentType = ChannelMediaContentType.Movie })
            .ToList();

        public int Calls => _calls;

        public InternalChannelFeatures GetChannelFeatures() => new();

        public bool IsEnabledFor(string userId) => true;

        public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ChannelItemResult { Items = Items.ToList(), TotalRecordCount = Items.Count });
        }

        public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
            => Task.FromResult(new DynamicImageResponse { HasImage = false });

        public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();
    }
}
