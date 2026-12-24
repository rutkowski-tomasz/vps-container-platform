namespace Adjutant.Tests;

public class CronTests
{
    private static DateTimeOffset T(string s) => DateTimeOffset.Parse(s + "Z", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("* * * * *", "2026-12-24T03:15:20", "2026-12-24T03:16:00")]
    [InlineData("15 3 * * *", "2026-12-24T03:15:00", "2026-12-25T03:15:00")]
    [InlineData("*/15 * * * *", "2026-12-24T03:16:00", "2026-12-24T03:30:00")]
    [InlineData("0 9-17/4 * * *", "2026-12-24T09:00:00", "2026-12-24T13:00:00")]
    [InlineData("5,50 * * * *", "2026-12-24T03:10:00", "2026-12-24T03:50:00")]
    [InlineData("0 0 29 2 *", "2027-03-01T00:00:00", "2028-02-29T00:00:00")]
    [InlineData("0 0 * * 7", "2026-12-24T00:00:00", "2026-12-27T00:00:00")]
    [InlineData("0 0 13 * 5", "2026-12-24T00:00:00", "2026-12-25T00:00:00")] // both day fields: either is enough
    [InlineData("0 0 */10 * 1", "2026-12-24T00:00:00", "2026-12-28T00:00:00")]
    [InlineData("@hourly", "2026-12-24T03:15:00", "2026-12-24T04:00:00")]
    [InlineData("@weekly", "2026-12-24T03:15:00", "2026-12-27T00:00:00")]
    [InlineData("@monthly", "2026-12-24T03:15:00", "2027-01-01T00:00:00")]
    public void Finds_the_next_time(string cron, string after, string next) => Assert.Equal(T(next), Cron.Parse(cron).Next(T(after)));

    [Theory]
    [InlineData("")] [InlineData("* * * *")] [InlineData("60 * * * *")] [InlineData("* 24 * * *")] [InlineData("* * 0 * *")] [InlineData("* * * 13 *")]
    [InlineData("* * * * 8")] [InlineData("5-1 * * * *")] [InlineData("*/0 * * * *")] [InlineData("*/x * * * *")] [InlineData("a * * * *")] [InlineData("1-2-3 * * * *")] [InlineData("-5 * * * *")]
    public void Refuses_nonsense(string cron) => Assert.Throws<Refusal>(() => Cron.Parse(cron));

    [Fact]
    public void Reads_times_in_any_zone_as_utc() => Assert.True(Cron.Parse("0 3 * * *").Matches(new DateTimeOffset(2026, 12, 24, 4, 0, 0, TimeSpan.FromHours(1))));

    [Fact]
    public void A_day_that_never_comes_has_no_next() => Assert.Null(Cron.Parse("0 0 31 2 *").Next(T("2026-01-01T00:00:00")));
}
