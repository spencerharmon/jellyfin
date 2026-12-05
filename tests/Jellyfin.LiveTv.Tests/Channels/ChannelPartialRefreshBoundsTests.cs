using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.LiveTv.Channels;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.LiveTv.Tests.Channels;

[Collection("Channel statics")]
public sealed class ChannelPartialRefreshBoundsTests
{
    [Theory]
    [InlineData(100)]
    [InlineData(10000)]
    public async Task Latest_DisjointPagesAndEmpty_AreBoundedAndNeverPrune(int size)
    {
        using var rig = new Rig(size);
        var before = rig.Items.ToDictionary(p => p.Key, p => p.Value.ParentId);
        for (var page = 0; page < 2; page++)
        {
            rig.Latest = new[] { rig.Info("movie" + page), rig.Info("episode" + page) };
            rig.Library.Invocations.Clear();
            var result = await rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
            Assert.Equal(2, result.Items.Count);
            Assert.Equal(rig.Latest.Select(i => rig.Id(i.Id)).Order(), result.Items.Select(i => i.Id).Order());
            rig.AssertBounded(2);
        }

        rig.Latest = Array.Empty<ChannelItemInfo>();
        rig.Library.Invocations.Clear();
        Assert.Empty((await rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None)).Items);
        rig.Library.Verify(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()), Times.Never);
        rig.AssertBounded(0);
        Assert.Equal(before.Count, rig.Items.Count);
        Assert.All(before, p => Assert.Equal(p.Value, rig.Items[p.Key].ParentId));
        rig.AssertEpisodeAndUserData("episode0");
    }

    [Fact]
    public async Task ChannelsRefreshFlag_UsesPartialHydrationWithoutAResultCatalogueQuery()
    {
        using var rig = new Rig(10000);
        rig.Latest = new[] { rig.Info("episode0") };
        var channels = await rig.Manager.GetChannelsInternalAsync(new ChannelQuery { RefreshLatestChannelItems = true });
        Assert.Equal(rig.ChannelId, Assert.Single(channels.Items).Id);
        rig.Library.Verify(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()), Times.Never);
        rig.AssertBounded(1);
        rig.AssertEpisodeAndUserData("episode0");
    }

    [Fact]
    public async Task Targeted_CancellationAfterProviderReturns_DoesNotPersist()
    {
        using var rig = new Rig(100);
        using var cts = new CancellationTokenSource();
        rig.Provider.As<IChannelItemRefresh>().Setup(p => p.GetChannelItemAsync("episode0", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await cts.CancelAsync();
                return rig.Info("episode0");
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.RefreshChannelItemAsync(rig.ChannelId, "episode0", cancellationToken: cts.Token));
        rig.Library.Verify(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);
        rig.AssertEpisodeAndUserData("episode0");
        rig.AssertBounded(1);
    }

    [Fact]
    public async Task Latest_FoldersAreNotRecursivelyDiscovered_AndNewMoviesAreHydrated()
    {
        using var rig = new Rig(100);
        rig.Latest = new[] { rig.Info("series"), rig.Info("movie-new") };
        var result = await rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
        Assert.Equal(rig.Id("movie-new"), Assert.Single(result.Items).Id);
        Assert.Equal(rig.ChannelId, rig.Items[rig.Id("movie-new")].ParentId);
        rig.Provider.Verify(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()), Times.Never);
        rig.AssertBounded(2);
    }

    [Fact]
    public async Task Latest_PreservesOrderingLimitAndRequestedIdIntersection()
    {
        using var rig = new Rig(100);
        rig.Latest = new[] { rig.Info("movie0"), rig.Info("movie1"), rig.Info("movie2") };
        var query = rig.Query();
        query.StartIndex = 1;
        query.Limit = 1;
        var result = await rig.Manager.GetLatestChannelItemsInternal(query, CancellationToken.None);
        Assert.Equal(rig.Id("movie1"), Assert.Single(result.Items).Id);
        Assert.Equal(3, result.TotalRecordCount);
        Assert.Equal(new[] { (ItemSortBy.DateCreated, SortOrder.Descending) }, query.OrderBy);
        query = rig.Query();
        query.ItemIds = new[] { rig.Id("movie0"), rig.Id("movie99") };
        result = await rig.Manager.GetLatestChannelItemsInternal(query, CancellationToken.None);
        Assert.Equal(rig.Id("movie0"), Assert.Single(result.Items).Id);
        query = rig.Query();
        query.ItemIds = new[] { rig.Id("movie99") };
        Assert.Empty((await rig.Manager.GetLatestChannelItemsInternal(query, CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Targeted_UsesExistingServiceAndKeepsEpisodeAncestryAndUserData()
    {
        using var rig = new Rig(10000);
        IChannelItemRefreshManager refresh = rig.Manager;
        await refresh.RefreshChannelItemAsync(rig.ChannelId, "episode0", new ChannelItemRefreshOptions { ForceProbe = false });
        await refresh.RefreshChannelItemAsync(rig.ChannelId, "movie0", new ChannelItemRefreshOptions { ForceProbe = false });
        rig.AssertEpisodeAndUserData("episode0");
        Assert.Equal(rig.ChannelId, rig.Items[rig.Id("movie0")].ParentId);
        Assert.Equal(40003, rig.Items.Count);
        rig.Provider.Verify(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()), Times.Never);
        rig.Library.Verify(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()), Times.Never);
        rig.AssertBounded(2);
    }

    [Fact]
    public async Task LatestAndTargeted_CancellationDoesNotPruneOrDetach()
    {
        using var rig = new Rig(100);
        using var cts = new CancellationTokenSource();
        rig.Latest = new[] { rig.Info("episode0") };
        rig.LatestProvider.Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns<ChannelLatestMediaSearch, CancellationToken>(async (_, _) =>
            {
                await cts.CancelAsync();
                return rig.Latest;
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.GetLatestChannelItemsInternal(rig.Query(), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.RefreshChannelItemAsync(rig.ChannelId, "episode0", cancellationToken: cts.Token));
        rig.AssertBounded(1);
        rig.AssertEpisodeAndUserData("episode0");
    }

    [Fact]
    public async Task Latest_CancellationBetweenMembers_LeavesCatalogueIntact()
    {
        using var rig = new Rig(100);
        using var cts = new CancellationTokenSource();
        rig.Latest = new[] { rig.Info("episode0"), rig.Info("episode1") };
        foreach (var info in rig.Latest)
        {
            info.DateModified = DateTime.UtcNow;
        }

        rig.Library.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns(async () => await cts.CancelAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.GetLatestChannelItemsInternal(rig.Query(), cts.Token));
        rig.Library.Verify(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(403, rig.Items.Count);
        rig.AssertEpisodeAndUserData("episode0");
        rig.AssertEpisodeAndUserData("episode1");
        rig.AssertBounded(2);
    }

    [Fact]
    public async Task ConcurrentInteractiveFolderAndPartialRefresh_DoNotReparentOrDeleteOtherFolders()
    {
        using var rig = new Rig(100);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.LatestProvider.Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.SetResult();
                await release.Task;
                return new[] { rig.Info("episode0") };
            });
        var latest = rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.AllowAuthoritative = true;
        rig.Root = Enumerable.Range(0, 100).Select(i => rig.Info("episode" + i)).ToList();
        var query = rig.Query();
        query.Parent = rig.Items[rig.Id("season")];
        await rig.Manager.GetChannelItemsInternal(query, new Progress<double>(), CancellationToken.None);
        await rig.Manager.RefreshChannelItemAsync(rig.ChannelId, "episode0", new ChannelItemRefreshOptions { ForceProbe = false });
        release.SetResult();
        await latest;
        Assert.Equal(403, rig.Items.Count);
        rig.Library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<BaseItem>(), It.IsAny<bool>()), Times.Never);
        rig.AssertEpisodeAndUserData("episode0");
    }

    [Fact]
    public async Task AuthoritativeFolder_StillPrunesMissingMembers()
    {
        using var rig = new Rig(100);
        rig.AllowAuthoritative = true;
        rig.Root = new List<ChannelItemInfo> { rig.Info("episode0") };
        var query = rig.Query();
        query.Parent = rig.Items[rig.Id("season")];
        await rig.Manager.GetChannelItemsInternal(query, new Progress<double>(), CancellationToken.None);
        Assert.True(rig.Items.ContainsKey(rig.Id("episode0")));
        Assert.False(rig.Items.ContainsKey(rig.Id("episode1")));
        Assert.True(rig.Items.ContainsKey(rig.Id("movie1")));
        rig.Library.Verify(l => l.GetItemIds(It.IsAny<InternalItemsQuery>()), Times.Once);
        rig.Library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<BaseItem>(), false), Times.Exactly(99));
    }

    private sealed class Rig : IDisposable
    {
        private readonly ILibraryManager _oldLibrary = BaseItem.LibraryManager;
        private readonly IServerConfigurationManager _oldConfig = BaseItem.ConfigurationManager;
        private readonly IProviderManager _oldProvider = BaseItem.ProviderManager;
        private readonly IRecordingsManager _oldRecordings = Video.RecordingsManager;
        private readonly string _temp = Path.Combine(Path.GetTempPath(), "channel-bounds-" + Guid.NewGuid().ToString("N"));
        private readonly UserItemData _userData = new() { Key = "watched", IsFavorite = true, Played = true, PlayCount = 7, PlaybackPositionTicks = 1234 };

        public Rig(int size)
        {
            Provider.As<IChannelItemRefresh>().Setup(p => p.GetChannelItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((id, _) => Task.FromResult(Info(id)));
            LatestProvider = Provider.As<ISupportsLatestMedia>();
            LatestProvider.Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult<IEnumerable<ChannelItemInfo>>(Latest));
            Provider.SetupGet(p => p.Name).Returns("Bounds");
            Provider.SetupGet(p => p.DataVersion).Returns("1");
            Provider.Setup(p => p.GetChannelFeatures()).Returns(new InternalChannelFeatures());
            Provider.Setup(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ChannelItemResult { Items = Root });
            var paths = Mock.Of<IServerApplicationPaths>(p => p.CachePath == _temp && p.InternalMetadataPath == _temp);
            var config = Mock.Of<IServerConfigurationManager>(c => c.ApplicationPaths == paths && c.Configuration == new ServerConfiguration());
            var providerManager = Mock.Of<IProviderManager>();
            BaseItem.LibraryManager = Library.Object;
            BaseItem.ConfigurationManager = config;
            BaseItem.ProviderManager = providerManager;
            Video.RecordingsManager = Mock.Of<IRecordingsManager>();
            Library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns<string, Type>((key, _) => Hash(key));
            Library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns<Guid>(id => Items.GetValueOrDefault(id)!);
            Library.Setup(l => l.CreateItem(It.IsAny<BaseItem>(), It.IsAny<BaseItem>())).Callback<BaseItem, BaseItem>((item, _) => Items[item.Id] = item);
            Library.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
                .Returns<BaseItem, BaseItem, ItemUpdateType, CancellationToken>((item, parent, _, _) =>
                {
                    Assert.Equal(item.ParentId, parent.Id);
                    Items[item.Id] = item;
                    return Task.CompletedTask;
                });
            Library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns<InternalItemsQuery>(q =>
            {
                Assert.True(AllowAuthoritative, "Catalogue-wide GetItemIds during partial refresh");
                return Items.Values.Where(i => i.ParentId.Equals(q.ParentId)).Select(i => i.Id).ToArray();
            });
            Library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>())).Returns<InternalItemsQuery>(q =>
            {
                Assert.True(AllowAuthoritative || q.ItemIds.Length > 0, "Unbounded GetItemsResult during partial refresh");
                IEnumerable<BaseItem> items = q.ItemIds.Length > 0 ? q.ItemIds.Select(id => Items[id]) : Items.Values.Where(i => i.ParentId.Equals(q.ParentId));
                if (q.IsFolder.HasValue)
                {
                    items = items.Where(i => i.IsFolder == q.IsFolder.Value);
                }

                var sorted = items.OrderByDescending(i => i.DateCreated).ToArray();
                return new QueryResult<BaseItem>(q.StartIndex, sorted.Length, sorted.Skip(q.StartIndex ?? 0).Take(q.Limit ?? int.MaxValue).ToArray());
            });
            Library.Setup(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<BaseItem>(), It.IsAny<bool>()))
                .Callback<BaseItem, DeleteOptions, BaseItem, bool>((item, _, _, _) =>
                {
                    Assert.True(AllowAuthoritative, "Deletion during partial refresh");
                    Items.Remove(item.Id);
                });
            var users = new Mock<IUserDataManager>(MockBehavior.Strict);
            users.Setup(u => u.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<BaseItem>())).Returns(_userData);
            Manager = new ChannelManager(Mock.Of<IUserManager>(), Mock.Of<IDtoService>(), Library.Object, NullLogger<ChannelManager>.Instance, config, Mock.Of<IFileSystem>(), users.Object, providerManager, new MemoryCache(new MemoryCacheOptions()), new[] { Provider.Object });
            Items[ChannelId] = new Channel { Id = ChannelId, ChannelId = ChannelId, Name = "Bounds", Path = Channel.GetInternalMetadataPath(_temp, ChannelId) };
            Add(new Series(), "series", ChannelId);
            Add(new Season(), "season", Id("series"));
            for (var i = 0; i < size; i++)
            {
                Add(new Series(), "unrelated-series" + i, ChannelId);
                Add(new Season(), "unrelated-season" + i, Id("unrelated-series" + i));
                Add(new Movie(), "movie" + i, ChannelId);
                Add(new Episode { SeasonId = Id("season"), SeriesId = Id("series"), SeriesPresentationUniqueKey = "series-key" }, "episode" + i, Id("season"));
            }
        }

        public Mock<ILibraryManager> Library { get; } = new();

        public Mock<IChannel> Provider { get; } = new();

        public Mock<ISupportsLatestMedia> LatestProvider { get; }

        public Dictionary<Guid, BaseItem> Items { get; } = new();

        public ChannelManager Manager { get; }

        public Guid ChannelId => Hash("Channel Bounds");

        public ChannelItemInfo[] Latest { get; set; } = Array.Empty<ChannelItemInfo>();

        public List<ChannelItemInfo> Root { get; set; } = new();

        public bool AllowAuthoritative { get; set; }

        public Guid Id(string external) => Hash(external + "Bounds16");

        public InternalItemsQuery Query() => new() { ChannelIds = new[] { ChannelId } };

        public ChannelItemInfo Info(string external) => new()
        {
            Id = external,
            Name = external,
            Type = external is "series" or "season" ? ChannelItemType.Folder : ChannelItemType.Media,
            FolderType = external == "series" ? ChannelFolderType.Series : ChannelFolderType.Season,
            ContentType = external.StartsWith("episode", StringComparison.Ordinal) ? ChannelMediaContentType.Episode : ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            SeriesName = external.StartsWith("episode", StringComparison.Ordinal) ? "Series" : null,
        };

        public void AssertBounded(int count)
        {
            Library.Verify(l => l.GetItemIds(It.IsAny<InternalItemsQuery>()), Times.Never);
            Assert.DoesNotContain(Library.Invocations, i => i.Method.Name is "GetItemList" or "GetItems" or "GetCount" or "GetRecursiveChildren");
            Assert.All(Library.Invocations.Where(i => i.Method.Name == "GetItemsResult"), i =>
            {
                var query = Assert.IsType<InternalItemsQuery>(i.Arguments[0]);
                Assert.InRange(query.ItemIds.Length, 1, count);
            });
            Library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<BaseItem>(), It.IsAny<bool>()), Times.Never);
            Assert.InRange(Library.Invocations.Count, 0, 20 + (count * 30));
        }

        public void AssertEpisodeAndUserData(string external)
        {
            var episode = Assert.IsType<Episode>(Items[Id(external)]);
            Assert.Equal(Id("season"), episode.ParentId);
            Assert.Equal(Id("season"), episode.SeasonId);
            Assert.Equal(Id("series"), episode.SeriesId);
            Assert.Equal("series-key", episode.SeriesPresentationUniqueKey);
            Assert.True(_userData.IsFavorite);
            Assert.True(_userData.Played);
            Assert.Equal(7, _userData.PlayCount);
            Assert.Equal(1234, _userData.PlaybackPositionTicks);
        }

        public void Dispose()
        {
            Manager.Dispose();
            BaseItem.LibraryManager = _oldLibrary;
            BaseItem.ConfigurationManager = _oldConfig;
            BaseItem.ProviderManager = _oldProvider;
            Video.RecordingsManager = _oldRecordings;
            if (Directory.Exists(_temp))
            {
                Directory.Delete(_temp, true);
            }
        }

        private static Guid Hash(string key) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

        private void Add(BaseItem item, string external, Guid parent)
        {
            item.Id = Id(external);
            item.ExternalId = external;
            item.Name = external;
            item.ParentId = parent;
            item.ChannelId = ChannelId;
            item.DateCreated = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Items.Count);
            item.DateLastRefreshed = DateTime.UtcNow;
            if (item is Episode episode)
            {
                episode.SeriesName = "Series";
            }

            Items[item.Id] = item;
        }
    }
}
