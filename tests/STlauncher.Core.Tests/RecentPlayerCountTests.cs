using STlauncher.Core.Server;

namespace STlauncher.Core.Tests;

public class RecentPlayerCountTests
{
    private const string Address = "example.test";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static ServerStatsSnapshot Reading(DateTimeOffset? at, int? online = 42, bool up = true) => new()
    {
        Server = new ServerStatsServer { Address = " EXAMPLE.test:25565 ", IsOnline = up, Online = online },
        UpdatedAt = at,
        Summary = new ServerStatsSummary { UpdatedAt = Now }
    };

    [Theory]
    [InlineData(-360)]
    [InlineData(-7200)]
    [InlineData(1)]
    [InlineData(null)]
    public void FreshSummaryCannotRescueExpiredFutureOrUndatedCount(int? seconds)
    {
        var stats = Reading(seconds.HasValue ? Now.AddSeconds(seconds.Value) : null);
        Assert.Null(RecentPlayerCount.Find(Address, Now, null, stats));
    }

    [Theory]
    [InlineData("other.test", 42, true)]
    [InlineData("example.test:25566", 42, true)]
    [InlineData(Address, 42, false)]
    [InlineData(Address, -1, true)]
    [InlineData(Address, null, true)]
    public void RejectsUnrelatedOrInvalidObservations(string address, int? online, bool up)
    {
        Assert.Null(RecentPlayerCount.Find(address, Now, null, Reading(Now, online, up)));
    }

    [Fact]
    public void NewestMatchingReadingWinsWithoutWritingRemoteObservationsToHistory()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var history = new ServerHistoryStore(Path.Combine(directory.FullName, "history.json"));
            var local = Now.AddMinutes(-2);
            history.Add(Address, 10, local);
            history.Add("other.test", 80, Now);
            history.Add(Address, 99, Now.AddMinutes(1));

            Assert.Equal(new RecentPlayerCount(10, local),
                RecentPlayerCount.Find(Address, Now, history, Reading(Now.AddSeconds(-359))));
            Assert.Equal(new RecentPlayerCount(0, Now),
                RecentPlayerCount.Find(Address, Now, history, Reading(Now, 0)));
            Assert.Equal(3, history.Samples.Count);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void UntaggedOrExpiredLocalSamplesCannotSupplyCount()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var history = new ServerHistoryStore(Path.Combine(directory.FullName, "history.json"));
            history.Add(Address, 10, Now.AddMinutes(-6));
            history.Add("", 80, Now);
            Assert.Equal(2, history.Samples.Count);
            Assert.Null(RecentPlayerCount.Find(Address, Now, history, null));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
