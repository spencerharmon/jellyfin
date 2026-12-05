using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Server.Integration.Tests;

/// <summary>
/// Owned TestServer + real SQLite repository, authenticated HTTP, and the actual
/// DI-registered ChannelManager. No production server, network media or plugin.
/// </summary>
public class ChannelPartialRefreshBoundsTests
{
    [Fact]
    public async Task Server_LatestAndTargeted_PreserveNonPageMoviesEpisodesAndUserData()
    {
        IEnumerable<ChannelItemInfo> latest = [];
        var provider = new Mock<IChannel>();
        provider.SetupGet(p => p.Name).Returns("Synthetic partial refresh rig");
        provider.SetupGet(p => p.DataVersion).Returns("1");
        provider.Setup(p => p.GetChannelFeatures()).Returns(new InternalChannelFeatures());
        provider.Setup(p => p.IsEnabledFor(It.IsAny<string>())).Returns(true);
        provider.As<ISupportsLatestMedia>().Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(latest));
        provider.As<IChannelItemRefresh>().Setup(p => p.GetChannelItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((id, _) => Task.FromResult(Info(id)));
        // The old implementation consumes this tiny root snapshot and deletes
        // the other movies and the series tree. It is deliberately not a full root.
        provider.Setup(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(new ChannelItemResult { Items = latest.ToList() }));

        using var owner = new JellyfinApplicationFactory();
        using var factory = owner.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton(provider.Object)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));
        var userDto = await AuthHelper.GetUserDtoAsync(client);
        var services = factory.Services;
        var channels = services.GetRequiredService<IChannelManager>();
        var targeted = services.GetRequiredService<IChannelItemRefreshManager>();
        Assert.Same(channels, targeted);
        var lib = services.GetRequiredService<ILibraryManager>();
        var data = services.GetRequiredService<IUserDataManager>();
        var user = services.GetRequiredService<IUserManager>().GetUserById(userDto.Id)!;
        var channelId = lib.GetNewItemId("Channel " + provider.Object.Name, typeof(Channel));
        // Initialize the channel via the public manager, then seed a persisted
        // movie + series/season/episode catalogue using the real library service.
        await channels.GetChannelsInternalAsync(new ChannelQuery());
        var channel = Assert.IsType<Channel>(lib.GetItemById(channelId));
        var series = Seed(new Series(), "series", channel);
        var season = Seed(new Season { IndexNumber = 1 }, "season", series);
        var movies = new List<BaseItem>();
        var episodes = new List<BaseItem>();
        for (var i = 0; i < 12; i++)
        {
            movies.Add(Seed(new Movie(), "movie" + i, channel));
            episodes.Add(Seed(new Episode { IndexNumber = i + 1, ParentIndexNumber = 1 }, "episode" + i, season));
        }

        var all = movies.Concat(episodes).ToArray();
        foreach (var item in all)
        {
            var state = data.GetUserData(user, item);
            Assert.NotNull(state);
            state.Played = true;
            state.PlayCount = 7;
            state.IsFavorite = true;
            state.PlaybackPositionTicks = 123456;
            data.SaveUserData(user, item, state, UserDataSaveReason.UpdateUserData, CancellationToken.None);
        }

        latest = [Info("movie0"), Info("episode0")];
        await AssertPage(movies[0], episodes[0]);
        latest = [Info("movie1"), Info("episode1")];
        await AssertPage(movies[1], episodes[1]);
        latest = [];
        await AssertPage();
        await targeted.RefreshChannelItemAsync(channelId, "movie0", new ChannelItemRefreshOptions { ForceProbe = false });
        await targeted.RefreshChannelItemAsync(channelId, "episode0", new ChannelItemRefreshOptions { ForceProbe = false });

        foreach (var item in all)
        {
            await item.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(services.GetRequiredService<IFileSystem>()))
                {
                    MetadataRefreshMode = MetadataRefreshMode.None,
                    ImageRefreshMode = MetadataRefreshMode.None,
                    EnableRemoteContentProbe = false,
                    ForceSave = true,
                },
                CancellationToken.None);
        }

        // HTTP reads exercise repository + DTO/user-data services, not just the
        // object references used by the seeding code.
        foreach (var item in all)
        {
            using var response = await client.GetAsync($"Users/{user.Id}/Items/{item.Id}");
            response.EnsureSuccessStatusCode();
            var dto = await response.Content.ReadFromJsonAsync<BaseItemDto>(JsonDefaults.Options);
            Assert.NotNull(dto);
            Assert.Equal(item.Id, dto.Id);
            Assert.Equal(item is Episode ? season.Id : channel.Id, dto.ParentId);
            Assert.NotNull(dto.UserData);
            Assert.True(dto.UserData.Played);
            Assert.True(dto.UserData.IsFavorite);
            Assert.Equal(7, dto.UserData.PlayCount);
            Assert.Equal(123456, dto.UserData.PlaybackPositionTicks);
            if (item is Episode)
            {
                Assert.Equal(series.Id, dto.SeriesId);
                Assert.Equal(season.Id, dto.SeasonId);
            }
        }

        // Fresh EF context bypasses LibraryManager's object cache: assert the
        // actual persisted rows and hierarchy survived every page and refresh.
        await using var db = await services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>().CreateDbContextAsync();
        var rows = await db.BaseItems.AsNoTracking().Where(i => i.ChannelId.Equals(channelId)).ToListAsync();
        Assert.Equal(27, rows.Count);
        foreach (var item in all)
        {
            var row = Assert.Single(rows, row => row.Id.Equals(item.Id));
            Assert.Equal(item is Episode ? season.Id : channel.Id, row.ParentId);
            if (item is Episode)
            {
                Assert.Equal(series.Id, row.SeriesId);
                Assert.Equal(season.Id, row.SeasonId);
                Assert.Equal(series.GetPresentationUniqueKey(), row.SeriesPresentationUniqueKey);
            }
        }

        Assert.NotNull(lib.GetItemById(series.Id));
        Assert.NotNull(lib.GetItemById(season.Id));
        provider.Verify(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()), Times.Never);

        BaseItem Seed(BaseItem item, string externalId, BaseItem parent)
        {
            item.Id = lib.GetNewItemId(externalId + provider.Object.Name + "16", item.GetType());
            item.ExternalId = externalId;
            item.ChannelId = channelId;
            item.ParentId = parent.Id;
            item.Name = externalId;
            item.PresentationUniqueKey = item.CreatePresentationUniqueKey();
            if (item is Episode episode)
            {
                episode.SeriesId = episode.FindSeriesId();
                episode.SeasonId = episode.FindSeasonId();
                episode.SeriesPresentationUniqueKey = episode.FindSeriesPresentationUniqueKey();
            }

            item.DateCreated = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(item is Movie ? 1 : 0);
            item.DateLastRefreshed = DateTime.UtcNow;
            lib.CreateItem(item, parent);
            return item;
        }

        async Task AssertPage(params BaseItem[] expected)
        {
            using var response = await client.GetAsync($"Channels/Items/Latest?channelIds={channelId}&limit=2");
            response.EnsureSuccessStatusCode();
            foreach (var survivor in new[] { movies[^1], episodes[^1] })
            {
                using var untouched = await client.GetAsync($"Users/{user.Id}/Items/{survivor.Id}");
                Assert.True(untouched.IsSuccessStatusCode, $"Non-page {survivor.ExternalId} disappeared: {untouched.StatusCode}");
            }

            var page = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            Assert.NotNull(page);
            Assert.Equal(expected.Select(i => i.Id), page.Items.Select(i => i.Id));
        }
    }

    private static ChannelItemInfo Info(string id) => new()
    {
        Id = id,
        Name = "refreshed " + id,
        Type = ChannelItemType.Media,
        ContentType = id.StartsWith("episode", StringComparison.Ordinal) ? ChannelMediaContentType.Episode : ChannelMediaContentType.Movie,
        MediaType = ChannelMediaType.Video,
        IndexNumber = 1,
        ParentIndexNumber = 1,
    };
}
