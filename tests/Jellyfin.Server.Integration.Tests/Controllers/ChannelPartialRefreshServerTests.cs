using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Server.Integration.Tests.Controllers;

/// <summary>
/// An owned in-process Jellyfin HTTP server with its real SQLite repository,
/// library/user-data services and ChannelManager. Only the content plugin is synthetic.
/// No URL, credentials or data from a deployed server are accepted by this rig.
/// </summary>
public sealed class ChannelPartialRefreshServerTests
{
    [Fact]
    public async Task LatestHttpAndTargetedService_PreserveNonPageMoviesEpisodesAndPersistedUserData()
    {
        const string name = "Partial refresh rig";
        var provider = new Mock<IChannel>();
        provider.SetupGet(p => p.Name).Returns(name);
        provider.SetupGet(p => p.DataVersion).Returns("1");
        provider.Setup(p => p.GetChannelFeatures()).Returns(new InternalChannelFeatures());
        provider.Setup(p => p.IsEnabledFor(It.IsAny<string>())).Returns(true);
        var page = new[] { Info("movie0"), Info("episode0") };
        provider.As<ISupportsLatestMedia>().Setup(p => p.GetLatestMedia(It.IsAny<ChannelLatestMediaSearch>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult<IEnumerable<ChannelItemInfo>>(page));
        provider.As<IChannelItemRefresh>().Setup(p => p.GetChannelItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((id, _) => Task.FromResult(Info(id)));
        // The old implementation used this flattened root as a catalogue snapshot.
        provider.Setup(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ChannelItemResult { Items = page.ToList() });

        await using var factory = new JellyfinApplicationFactory();
        await using var server = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(provider.Object)));
        using var client = server.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));
        var services = server.Services;
        var library = services.GetRequiredService<ILibraryManager>();
        var repository = services.GetRequiredService<IItemRepository>();
        var users = services.GetRequiredService<IUserManager>();
        var userData = services.GetRequiredService<IUserDataManager>();
        var userDto = await AuthHelper.GetUserDtoAsync(client);
        var user = users.GetUserById(userDto.Id)!;
        var channelId = library.GetNewItemId("Channel " + name, typeof(Channel));
        var channel = new Channel { Id = channelId, ChannelId = channelId, Name = name };
        library.CreateItem(channel, null!);
        Guid Id(string external, Type type) => library.GetNewItemId(external + name + "16", type);
        var series = new Series { Id = Id("series", typeof(Series)), Name = "Rig series", PresentationUniqueKey = "rig-series", ExternalId = "series", ChannelId = channelId, ParentId = channelId };
        library.CreateItem(series, channel);
        var season = new Season { Id = Id("season", typeof(Season)), Name = "Rig season", PresentationUniqueKey = "rig-season", ExternalId = "season", ChannelId = channelId, ParentId = series.Id, IndexNumber = 1, SeriesId = series.Id };
        library.CreateItem(season, series);
        var seeded = new List<BaseItem>();
        for (var i = 0; i < 24; i++)
        {
            var movie = new Movie { Id = Id("movie" + i, typeof(Movie)), Name = "movie" + i, PresentationUniqueKey = "rig-movie" + i, ExternalId = "movie" + i, ChannelId = channelId, ParentId = channelId, DateCreated = DateTime.UtcNow.AddMinutes(-i), DateLastRefreshed = DateTime.UtcNow };
            var episode = new Episode { Id = Id("episode" + i, typeof(Episode)), Name = "episode" + i, PresentationUniqueKey = "rig-episode" + i, ExternalId = "episode" + i, ChannelId = channelId, ParentId = season.Id, SeasonId = season.Id, SeriesId = series.Id, SeriesName = "Rig series", SeriesPresentationUniqueKey = series.PresentationUniqueKey, IndexNumber = i + 1, ParentIndexNumber = 1, DateCreated = DateTime.UtcNow.AddMinutes(-i), DateLastRefreshed = DateTime.UtcNow };
            library.CreateItem(movie, channel);
            library.CreateItem(episode, season);
            seeded.Add(movie);
            seeded.Add(episode);
            var data = userData.GetUserData(user, movie);
            Assert.NotNull(data);
            data.Played = true;
            data.PlayCount = 3;
            data.IsFavorite = true;
            userData.SaveUserData(user, movie, data, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
            data = userData.GetUserData(user, episode);
            Assert.NotNull(data);
            data.Played = true;
            data.PlayCount = 5;
            data.PlaybackPositionTicks = 1234567;
            userData.SaveUserData(user, episode, data, UserDataSaveReason.PlaybackProgress, CancellationToken.None);
        }

        var persistedUserDataBefore = await SnapshotUserData(services, user.Id);
        for (var i = 0; i < 2; i++)
        {
            page = new[] { Info("movie" + i), Info("episode" + i) };
            using var response = await client.GetAsync($"/Channels/Items/Latest?channelIds={channelId}&limit=2");
            response.EnsureSuccessStatusCode();
            Assert.IsType<Movie>(repository.RetrieveItem(Id("movie23", typeof(Movie))));
            Assert.IsType<Episode>(repository.RetrieveItem(Id("episode23", typeof(Episode))));
            Assert.NotNull(repository.RetrieveItem(series.Id));
            Assert.NotNull(repository.RetrieveItem(season.Id));
            var latest = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
            Assert.NotNull(latest);
            Assert.Equal(new[] { Id("movie" + i, typeof(Movie)), Id("episode" + i, typeof(Episode)) }.Order(), latest.Items.Select(item => item.Id).Order());
            var refresh = services.GetRequiredService<IChannelItemRefreshManager>();
            await refresh.RefreshChannelItemAsync(channelId, "movie" + i, new ChannelItemRefreshOptions { ForceProbe = false });
            await refresh.RefreshChannelItemAsync(channelId, "episode" + i, new ChannelItemRefreshOptions { ForceProbe = false });
        }

        page = Array.Empty<ChannelItemInfo>();
        using var emptyResponse = await client.GetAsync($"/Channels/Items/Latest?channelIds={channelId}");
        emptyResponse.EnsureSuccessStatusCode();
        var empty = await emptyResponse.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options);
        Assert.NotNull(empty);
        Assert.Empty(empty.Items);
        // Retrieve directly from SQLite, not LibraryManager's object cache.
        foreach (var original in seeded)
        {
            var persisted = repository.RetrieveItem(original.Id);
            Assert.NotNull(persisted);
            Assert.Equal(original.Id, persisted.Id);
            Assert.Equal(original.ParentId, persisted.ParentId);
            var data = userData.GetUserData(user, persisted);
            Assert.NotNull(data);
            Assert.True(data.Played);
            if (persisted is Episode episode)
            {
                Assert.Equal(season.Id, episode.ParentId);
                Assert.Equal(season.Id, episode.SeasonId);
                Assert.Equal(series.Id, episode.SeriesId);
                Assert.Equal(series.PresentationUniqueKey, episode.SeriesPresentationUniqueKey);
                Assert.Equal(5, data.PlayCount);
                Assert.Equal(1234567, data.PlaybackPositionTicks);
            }
            else
            {
                Assert.Equal(channelId, persisted.ParentId);
                Assert.True(data.IsFavorite);
                Assert.Equal(3, data.PlayCount);
            }

            using var detail = await client.GetAsync($"/Users/{user.Id}/Items/{original.Id}");
            detail.EnsureSuccessStatusCode();
            var dto = await detail.Content.ReadFromJsonAsync<BaseItemDto>(JsonDefaults.Options);
            Assert.NotNull(dto);
            Assert.Equal(original.Id, dto.Id);
        }

        Assert.NotNull(repository.RetrieveItem(series.Id));
        Assert.NotNull(repository.RetrieveItem(season.Id));
        Assert.Equal(persistedUserDataBefore, await SnapshotUserData(services, user.Id));
        provider.Verify(p => p.GetChannelItems(It.IsAny<InternalChannelItemQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<string> SnapshotUserData(IServiceProvider services, Guid userId)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>().CreateDbContextAsync();
        var rows = await db.UserData.AsNoTracking().Where(u => u.UserId.Equals(userId))
            .OrderBy(u => u.ItemId).ThenBy(u => u.CustomDataKey)
            .Select(u => new { u.ItemId, u.UserId, u.CustomDataKey, u.IsFavorite, u.Played, u.PlayCount, u.PlaybackPositionTicks })
            .ToListAsync();
        Assert.True(rows.Count >= 48, "All synthetic items must have persisted user data");
        return JsonSerializer.Serialize(rows);
    }

    private static ChannelItemInfo Info(string id) => new()
    {
        Id = id,
        Name = id,
        Type = ChannelItemType.Media,
        MediaType = ChannelMediaType.Video,
        ContentType = id.StartsWith("movie", StringComparison.Ordinal) ? ChannelMediaContentType.Movie : ChannelMediaContentType.Episode,
        SeriesName = id.StartsWith("episode", StringComparison.Ordinal) ? "Rig series" : null,
        ParentIndexNumber = 1,
        IndexNumber = int.Parse(id.AsSpan(id.StartsWith("movie", StringComparison.Ordinal) ? 5 : 7), System.Globalization.CultureInfo.InvariantCulture) + 1,
    };
}
