using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaCccDe.Api;
using Jellyfin.Plugin.MediaCccDe.Models;
using Jellyfin.Plugin.MediaCccDe.Services;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.MediaCccDe.Tests.Unit
{
    public class ConferenceScheduleCacheTests
    {
        [Fact]
        public async Task GetConferencesAsync_uses_the_cached_list_within_the_window()
        {
            var api = new Mock<IMediaCccApiClient>(MockBehavior.Strict);
            api.Setup(a => a.GetConferencesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<ConferenceDto> { new() { Id = 1, Acronym = "37c3" } });
            var cache = new ConferenceScheduleCache(api.Object);

            var first = await cache.GetConferencesAsync(CancellationToken.None);
            var second = await cache.GetConferencesAsync(CancellationToken.None);

            Assert.Same(first, second);
            api.Verify(a => a.GetConferencesAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetAsync_keeps_events_that_have_no_parseable_date()
        {
            var api = new Mock<IMediaCccApiClient>(MockBehavior.Strict);
            api.Setup(a => a.GetConferenceAsync("37c3", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ConferenceDto
                {
                    Acronym = "37c3",
                    Events = new List<EventDto>
                    {
                        new() { Guid = "dated", Slug = "dated", Date = "2023-12-27T10:00:00+01:00" },
                        new() { Guid = "undated", Slug = "undated", Date = null }
                    }
                });
            var cache = new ConferenceScheduleCache(api.Object);

            var schedule = await cache.GetAsync("37c3", CancellationToken.None);

            Assert.NotNull(schedule);
            Assert.Equal(2, schedule!.Events.Count);
            Assert.True(schedule.ByGuid.ContainsKey("dated"));
            Assert.False(schedule.ByGuid.ContainsKey("undated"));
        }
    }
}
