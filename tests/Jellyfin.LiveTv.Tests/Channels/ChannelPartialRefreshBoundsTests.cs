using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.LiveTv.Channels;
using MediaBrowser.Common.Extensions;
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

[Collection("Channel persistence statics")]
public class ChannelPartialRefreshBoundsTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(2500)]
    public async Task Latest_DisjointPagesAndEmpty_AreBoundedAndNeverPrune(int families)
    {
        using var rig = new Rig(families);
        var movie = rig.Item("movie0");
        var episode = rig.Item("episode0");
        var parent = episode.ParentId;
        var keys = episode.GetUserDataKeys().ToArray();
        rig.Latest = [rig.Info("movie0"), rig.Info("episode0"), rig.Info("series0")];
        var result = await rig.Manager.GetLatestChannelItemsInternal(rig.Query(limit: 1), CancellationToken.None);
        Assert.Single(result.Items);
        Assert.Equal(movie.Id, result.Items[0].Id);
        Assert.Equal(2, result.TotalRecordCount);
        Assert.Equal(parent, episode.ParentId);
        Assert.Equal(keys, episode.GetUserDataKeys());
        Assert.InRange(rig.Lookups, 1, 40);
        Assert.Equal(3, rig.ResultIds.Single().Length);
        Assert.Equal((ItemSortBy.DateCreated, SortOrder.Descending), rig.Order.Single());
        Assert.Equal(0, rig.Deleted);
        Assert.Equal(0, rig.IdEnumerations);
        Assert.Equal(0, rig.FolderRequests);

        rig.Latest = [rig.Info("movie1"), rig.Info("episode1")];
        var second = await rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
        Assert.Equal(new[] { rig.Item("movie1").Id, rig.Item("episode1").Id }, second.Items.Select(i => i.Id));
        Assert.Same(movie, rig.Items[movie.Id]);
        Assert.Same(episode, rig.Items[episode.Id]);
        Assert.Equal(1 + (families * 4), rig.Items.Count);
        rig.Latest = [];
        var empty = await rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
        Assert.Empty(empty.Items);
        Assert.Equal(2, rig.ResultIds.Count);
        Assert.Equal(0, rig.IdEnumerations);
        Assert.Equal(0, rig.Deleted);
        Assert.Equal(0, rig.FolderRequests);
    }

    [Fact]
    public async Task Targeted_UsesExistingService_KeepsIdentityParentAndUserDataKeys()
    {
        using var rig = new Rig(2500);
        var movie = rig.Item("movie0");
        var episode = rig.Item("episode0");
        var parent = episode.ParentId;
        var keys = episode.GetUserDataKeys().ToArray();
        IChannelItemRefreshManager service = rig.Manager;
        await service.RefreshChannelItemAsync(rig.Channel.Id, "movie0");
        await service.RefreshChannelItemAsync(rig.Channel.Id, "episode0");
        Assert.Same(movie, rig.Items[movie.Id]);
        Assert.Same(episode, rig.Items[episode.Id]);
        Assert.Equal(parent, episode.ParentId);
        Assert.Equal(keys, episode.GetUserDataKeys());
        Assert.Equal("refreshed episode0", episode.Name);
        Assert.Equal(2, rig.TargetedRequests);
        Assert.Equal(2, rig.Updates);
        Assert.InRange(rig.Lookups, 1, 35);
        Assert.Empty(rig.ResultIds);
        Assert.Equal(0, rig.IdEnumerations);
        Assert.Equal(0, rig.FolderRequests);
        Assert.Equal(0, rig.Deleted);
        Assert.Equal(10001, rig.Items.Count);
    }

    [Fact]
    public async Task Latest_OrdinaryPluginWithoutTargetedCapability_HydratesOnlyReturnedMembers()
    {
        using var rig = new Rig(10, targeted: false);
        rig.Latest = [rig.Info("movie-new"), rig.Info("episode0")];
        var parent = rig.Item("episode0").ParentId;
        var result = await rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(42, rig.Items.Count);
        Assert.Equal(parent, rig.Item("episode0").ParentId);
        Assert.Equal(0, rig.FolderRequests);
        Assert.Equal(0, rig.IdEnumerations);
    }

    [Fact]
    public async Task Latest_CancellationDuringPage_DoesNotDeleteOrQueryCatalogue()
    {
        using var rig = new Rig(10);
        using var cts = new CancellationTokenSource();
        rig.Latest = CancelledPage();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.GetLatestChannelItemsInternal(rig.Query(), cts.Token));
        Assert.Empty(rig.ResultIds);
        Assert.Equal(0, rig.IdEnumerations);
        Assert.Equal(0, rig.Deleted);
        Assert.Equal(41, rig.Items.Count);

        IEnumerable<ChannelItemInfo> CancelledPage()
        {
            yield return rig.Info("episode0");
            cts.Cancel();
            yield return rig.Info("movie0");
        }
    }

    [Fact]
    public async Task Targeted_PreCancelled_DoesNotCallProviderOrRepository()
    {
        using var rig = new Rig(10);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.RefreshChannelItemAsync(rig.Channel.Id, "episode0", cancellationToken: new CancellationToken(true)));
        Assert.Equal(0, rig.TargetedRequests);
        Assert.Equal(0, rig.Lookups);
        Assert.Empty(rig.ResultIds);
    }

    [Fact]
    public async Task Latest_ConcurrentInteractiveTargetedRefresh_IsSerializedAndRetainsHierarchy()
    {
        using var rig = new Rig(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.As<ISupportsLatestMedia>().Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.SetResult();
                await release.Task;
                return new[] { rig.Info("episode0") };
            });
        var parent = rig.Item("episode0").ParentId;
        var latest = rig.Manager.GetLatestChannelItemsInternal(rig.Query(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var interactive = rig.Manager.RefreshChannelItemAsync(rig.Channel.Id, "episode0");
        Assert.False(interactive.IsCompleted);
        release.SetResult();
        await Task.WhenAll(latest, interactive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(parent, rig.Item("episode0").ParentId);
        Assert.Equal(41, rig.Items.Count);
        Assert.Equal(0, rig.Deleted);
        Assert.Equal(0, rig.IdEnumerations);
    }

    [Fact]
    public async Task Latest_OffsetLimitAndExplicitIds_ApplyOnlyToRefreshedMembers()
    {
        using var rig = new Rig(2500);
        rig.Latest = [rig.Info("episode0"), rig.Info("movie0")];
        var query = rig.Query(limit: 1);
        query.StartIndex = 1;
        var page = await rig.Manager.GetLatestChannelItemsInternal(query, CancellationToken.None);
        Assert.Equal(rig.Item("episode0").Id, Assert.Single(page.Items).Id);
        Assert.Equal(2, page.TotalRecordCount);
        var excluded = rig.Query();
        excluded.ItemIds = [rig.Item("movie1").Id];
        Assert.Empty((await rig.Manager.GetLatestChannelItemsInternal(excluded, CancellationToken.None)).Items);
        Assert.Single(rig.ResultIds);
    }

    [Fact]
    public async Task Latest_CancelledEmptyProviderResponse_PropagatesCancellation()
    {
        using var rig = new Rig(10);
        using var cts = new CancellationTokenSource();
        rig.Provider.As<ISupportsLatestMedia>().Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await cts.CancelAsync();
                return Array.Empty<ChannelItemInfo>();
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Manager.GetLatestChannelItemsInternal(rig.Query(), cts.Token));
        Assert.Empty(rig.ResultIds);
        Assert.Equal(0, rig.IdEnumerations);
        Assert.Equal(0, rig.Deleted);
    }

    [Fact]
    public async Task Latest_ConcurrentInteractiveFolderRefresh_WaitsBeforeReconciling()
    {
        using var rig = new Rig(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.As<ISupportsLatestMedia>().Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.SetResult();
                await release.Task;
                return new[] { rig.Info("episode0") };
            });
        // GetChannelsInternalAsync drives the periodic latest refresh without a
        // result query, concurrently with an ordinary interactive folder browse.
        var latest = rig.Manager.GetChannelsInternalAsync(new ChannelQuery { RefreshLatestChannelItems = true });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Authoritative = true;
        rig.FolderPage = [rig.Info("episode0")];
        var query = rig.Query();
        query.Parent = rig.Item("season0");
        var interactive = rig.Manager.GetChannelItemsInternal(query, new Progress<double>(), CancellationToken.None);
        Assert.False(interactive.IsCompleted);
        Assert.Equal(0, rig.FolderRequests);
        Assert.Equal(0, rig.IdEnumerations);
        release.SetResult();
        await Task.WhenAll(latest, interactive).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, rig.IdEnumerations);
        Assert.Equal(0, rig.Deleted);
        Assert.Equal(41, rig.Items.Count);
    }

    [Fact]
    public async Task AuthoritativeFolder_StillPrunesMissingMembers()
    {
        using var rig = new Rig(10);
        rig.Authoritative = true;
        var season = rig.Item("season0");
        var extra = new Episode { Id = Guid.NewGuid(), Name = "removed", ParentId = season.Id, ChannelId = rig.Channel.Id };
        rig.Items.Add(extra.Id, extra);
        rig.FolderPage = [rig.Info("episode0")];
        var query = rig.Query();
        query.Parent = season;
        await rig.Manager.GetChannelItemsInternal(query, new Progress<double>(), CancellationToken.None);
        Assert.False(rig.Items.ContainsKey(extra.Id));
        Assert.True(rig.Items.ContainsKey(rig.Item("episode0").Id));
        Assert.True(rig.Items.ContainsKey(rig.Item("movie1").Id));
        Assert.Equal(1, rig.Deleted);
        Assert.Equal(1, rig.IdEnumerations);
        Assert.Equal(1, rig.FolderRequests);
    }

    private sealed class Rig : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "channel-bounds-" + Guid.NewGuid().ToString("N"));
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        private readonly Action _restoreStatics;

        public Rig(int families, bool targeted = true)
        {
            var lib = new Mock<ILibraryManager>();
            var providers = new Mock<IProviderManager>();
            var paths = new Mock<IServerApplicationPaths>();
            paths.SetupGet(p => p.InternalMetadataPath).Returns(_path);
            paths.SetupGet(p => p.CachePath).Returns(_path);
            var config = new Mock<IServerConfigurationManager>();
            config.SetupGet(c => c.ApplicationPaths).Returns(paths.Object);
            config.SetupGet(c => c.Configuration).Returns(new ServerConfiguration());
            var oldRecordings = Video.RecordingsManager;
            var oldLibrary = BaseItem.LibraryManager;
            var oldConfig = BaseItem.ConfigurationManager;
            var oldProvider = BaseItem.ProviderManager;
            var oldLogger = BaseItem.Logger;
            _restoreStatics = () =>
            {
                Video.RecordingsManager = oldRecordings;
                BaseItem.LibraryManager = oldLibrary;
                BaseItem.ConfigurationManager = oldConfig;
                BaseItem.ProviderManager = oldProvider;
                BaseItem.Logger = oldLogger;
            };
            Video.RecordingsManager = Mock.Of<IRecordingsManager>();
            BaseItem.LibraryManager = lib.Object;
            BaseItem.ConfigurationManager = config.Object;
            BaseItem.ProviderManager = providers.Object;
            BaseItem.Logger = NullLogger<BaseItem>.Instance;
            lib.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns<string, Type>((key, type) => (key + type.Name).GetMD5());
            lib.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns<Guid>(id =>
            {
                Lookups++;
                return Items.GetValueOrDefault(id);
            });
            lib.Setup(l => l.CreateItem(It.IsAny<BaseItem>(), It.IsAny<BaseItem>())).Callback<BaseItem, BaseItem>((item, _) => Items[item.Id] = item);
            lib.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
                .Callback(() => Updates++).Returns(Task.CompletedTask);
            lib.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns<InternalItemsQuery>(q =>
            {
                IdEnumerations++;
                Assert.True(Authoritative, "non-authoritative catalogue ID enumeration");
                return Items.Values.Where(i => i.ParentId.Equals(q.ParentId)).Select(i => i.Id).ToArray();
            });
            lib.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>())).Returns<InternalItemsQuery>(q =>
            {
                ResultIds.Add(q.ItemIds);
                Order = q.OrderBy.ToArray();
                Assert.True(Authoritative || q.ItemIds.Length > 0, "unbounded result query");
                IEnumerable<BaseItem> items = Authoritative ? Items.Values.Where(i => i.ParentId.Equals(q.ParentId)) : q.ItemIds.Select(id => Items[id]);
                if (q.IsFolder == false)
                {
                    items = items.Where(i => !i.IsFolder);
                }

                var ordered = items.OrderByDescending(i => i.DateCreated).ToArray();
                return new QueryResult<BaseItem>(q.StartIndex, ordered.Length, ordered.Skip(q.StartIndex ?? 0).Take(q.Limit ?? int.MaxValue).ToArray());
            });
            lib.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Throws(new InvalidOperationException("catalogue enumeration"));
            lib.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<bool>())).Throws(new InvalidOperationException("catalogue enumeration"));
            lib.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>(), It.IsAny<List<BaseItem>>())).Throws(new InvalidOperationException("catalogue enumeration"));
            lib.Setup(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<BaseItem>(), It.IsAny<bool>()))
                .Callback<BaseItem, DeleteOptions, BaseItem, bool>((item, _, _, _) =>
                {
                    Deleted++;
                    Assert.True(Authoritative);
                    Items.Remove(item.Id);
                });
            Provider.SetupGet(p => p.Name).Returns("Bounded synthetic channel");
            Provider.SetupGet(p => p.DataVersion).Returns("1");
            Provider.Setup(p => p.GetChannelFeatures()).Returns(new InternalChannelFeatures());
            Provider.As<ISupportsLatestMedia>().Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>())).Returns(() => Task.FromResult(Latest));
            if (targeted)
            {
                Provider.As<IChannelItemRefresh>().Setup(p => p.GetChannelItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns<string, CancellationToken>((id, _) =>
                {
                    TargetedRequests++;
                    return Task.FromResult(Info(id));
                });
            }

            Provider.Setup(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>())).Returns(() =>
            {
                FolderRequests++;
                Assert.True(Authoritative, "latest must call GetLatestMedia, never enumerate folders");
                return Task.FromResult(new ChannelItemResult { Items = FolderPage });
            });
            Channel = new Channel { Id = lib.Object.GetNewItemId("Channel " + Provider.Object.Name, typeof(Channel)), Name = Provider.Object.Name };
            Channel.ChannelId = Channel.Id;
            Channel.Path = Channel.GetInternalMetadataPath(_path, Channel.Id);
            Items.Add(Channel.Id, Channel);
            for (var i = 0; i < families; i++)
            {
                var series = Seed(new Series(), "series" + i, Channel);
                var season = Seed(new Season(), "season" + i, series);
                Seed(new Episode { IndexNumber = 1, ParentIndexNumber = 1, SeriesId = series.Id, SeasonId = season.Id }, "episode" + i, season);
                Seed(new Movie(), "movie" + i, Channel);
            }

            Manager = new ChannelManager(Mock.Of<IUserManager>(), Mock.Of<IDtoService>(), lib.Object, NullLogger<ChannelManager>.Instance, config.Object, Mock.Of<IFileSystem>(), Mock.Of<IUserDataManager>(), providers.Object, _cache, [Provider.Object]);
            Lookups = 0;

            BaseItem Seed(BaseItem item, string externalId, BaseItem parent)
            {
                item.Id = lib.Object.GetNewItemId(externalId + Provider.Object.Name + "16", item.GetType());
                item.ExternalId = externalId;
                item.ChannelId = Channel.Id;
                item.ParentId = parent.Id;
                item.Name = externalId;
                item.DateCreated = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(item is Movie ? 1 : 0);
                item.DateLastRefreshed = item.DateCreated;
                Items.Add(item.Id, item);
                return item;
            }
        }

        public Dictionary<Guid, BaseItem> Items { get; } = new();

        public Mock<IChannel> Provider { get; } = new();

        public ChannelManager Manager { get; }

        public Channel Channel { get; }

        public IEnumerable<ChannelItemInfo> Latest { get; set; } = [];

        public List<ChannelItemInfo> FolderPage { get; set; } = [];

        public List<Guid[]> ResultIds { get; } = [];

        public (ItemSortBy, SortOrder)[] Order { get; private set; } = [];

        public bool Authoritative { get; set; }

        public int Lookups { get; private set; }

        public int IdEnumerations { get; private set; }

        public int FolderRequests { get; private set; }

        public int TargetedRequests { get; private set; }

        public int Deleted { get; private set; }

        public int Updates { get; private set; }

        public BaseItem Item(string id) => Items.Values.Single(i => i.ExternalId == id);

        public InternalItemsQuery Query(int? limit = null) => new() { ChannelIds = [Channel.Id], Limit = limit };

        public ChannelItemInfo Info(string id) => new()
        {
            Id = id,
            Name = "refreshed " + id,
            Type = id.StartsWith("series", StringComparison.Ordinal) ? ChannelItemType.Folder : ChannelItemType.Media,
            FolderType = ChannelFolderType.Series,
            ContentType = id.StartsWith("episode", StringComparison.Ordinal) ? ChannelMediaContentType.Episode : ChannelMediaContentType.Movie,
            MediaType = ChannelMediaType.Video,
            IndexNumber = 1,
            ParentIndexNumber = 1,
        };

        public void Dispose()
        {
            Manager.Dispose();
            _cache.Dispose();
            _restoreStatics();
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, recursive: true);
            }
        }
    }
}
