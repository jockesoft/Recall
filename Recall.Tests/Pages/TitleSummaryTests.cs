using AwesomeAssertions;
using Recall.Web.Domain.TheTvDb;
using Recall.Web.Pages.Shared;

namespace Recall.Tests.Pages;

[TestFixture]
public sealed class TitleSummaryTests
{
    private static SeriesAggregate Series(DateOnly? first, DateOnly? last, string status, bool keepUpdated, params int?[] seasons) =>
        new()
        {
            Network = "AMC",
            FirstAired = first,
            LastAired = last,
            Status = new SeriesStatus { Name = status, KeepUpdated = keepUpdated },
            Seasons = seasons.Select((n, i) => new SeasonSummary { Id = i + 1, Number = n }).ToList()
        };

    [Test]
    public void ForSeries_Should_ShowTheYearRange_SeasonCount_AndNetwork_ForAnEndedSeries()
    {
        var series = Series(new DateOnly(2008, 1, 20), new DateOnly(2013, 9, 29), "Ended", keepUpdated: false, 0, 1, 2, 3, 4, 5);

        TitleSummary.ForSeries(series).Should().Be("2008–2013 · 5 seasons · AMC", "the specials are not a season, and the status is a chip of its own");
    }

    [Test]
    public void ForSeries_Should_LeaveTheRangeOpen_WhileTheSeriesContinues()
    {
        var series = Series(new DateOnly(2022, 2, 18), new DateOnly(2025, 3, 21), "Continuing", keepUpdated: true, 1, 2);

        TitleSummary.ForSeries(series).Should().Be("2022– · 2 seasons · AMC");
    }

    [Test]
    public void ForSeries_Should_ShowOneYear_AndSingularSeason_ForAMiniSeries()
    {
        var series = Series(new DateOnly(2019, 5, 6), new DateOnly(2019, 6, 3), "Ended", keepUpdated: false, 1);

        TitleSummary.ForSeries(series).Should().Be("2019 · 1 season · AMC");
    }

    [Test]
    public void ForSeries_Should_LeaveOutWhatIsUnknown()
    {
        TitleSummary.ForSeries(new SeriesAggregate()).Should().BeNull();
        TitleSummary.ForSeries(new SeriesAggregate { Status = new SeriesStatus { Name = "Upcoming" } }).Should().BeNull();
        TitleSummary.ForSeries(new SeriesAggregate { Network = "Discovery" }).Should().Be("Discovery");
    }

    [Test]
    public void ForMovie_Should_ShowYear_Runtime_AndTheFirstStudio()
    {
        var movie = new MovieAggregate { ReleaseDate = new DateOnly(2023, 7, 19), RuntimeMinutes = 180, Studios = ["Universal Pictures", "Syncopy"] };

        TitleSummary.ForMovie(movie).Should().Be("2023 · 3 h 0 min · Universal Pictures");
    }

    [Test]
    public void ForMovie_Should_LeaveOutWhatIsUnknown()
    {
        TitleSummary.ForMovie(new MovieAggregate { RuntimeMinutes = 45 }).Should().Be("45 min");
        TitleSummary.Runtime(170).Should().Be("2 h 50 min");
        TitleSummary.ForMovie(new MovieAggregate { Year = "1995" }).Should().Be("1995");
        TitleSummary.ForMovie(new MovieAggregate()).Should().BeNull();
    }

    // ---- page titles ----------------------------------------------------------------

    [TestCase("Silo", 6, 8, "Descent", "Silo S06E08: Descent", TestName = "Everything known")]
    [TestCase("Silo", 6, 8, null, "Silo S06E08", TestName = "No title")]
    [TestCase("Silo", 6, 8, "  ", "Silo S06E08", TestName = "A blank title")]
    [TestCase("Silo", 3, 8, "TBA", "Silo S03E08", TestName = "TBA is no title")]
    [TestCase("Silo", 3, 8, "TBD", "Silo S03E08", TestName = "TBD is no title")]
    [TestCase("Silo", 3, 8, " tba ", "Silo S03E08", TestName = "TBA in lower case, with space around it")]
    [TestCase("Silo", 3, 8, "Tbd", "Silo S03E08", TestName = "TBD in mixed case")]
    [TestCase(null, null, null, "TBA", "Episode", TestName = "Nothing but TBA")]
    [TestCase("Silo", 3, 8, "TBA: The Beginning", "Silo S03E08: TBA: The Beginning", TestName = "A title that only starts with TBA")]
    [TestCase("Silo", 3, 8, "The TBD", "Silo S03E08: The TBD", TestName = "A title that only ends with TBD")]
    [TestCase("Silo", 3, 8, "T.B.A.", "Silo S03E08: T.B.A.", TestName = "A title that is not exactly TBA")]
    [TestCase("Silo", 12, 110, "Long", "Silo S12E110: Long", TestName = "More digits")]
    [TestCase("Silo", 0, 3, "Special", "Silo S00E03: Special", TestName = "A special")]
    [TestCase("Silo", null, null, "Loose", "Silo: Loose", TestName = "No numbers")]
    [TestCase("Silo", null, null, null, "Silo", TestName = "Only the series")]
    [TestCase(null, 6, 8, "Descent", "S06E08: Descent", TestName = "The series could not be read")]
    [TestCase(null, null, null, "Loose", "Loose", TestName = "Only the title")]
    [TestCase(null, null, null, null, "Episode", TestName = "Nothing known")]
    public void EpisodePageTitle_Should_NameTheSeries_TheEpisode_AndItsTitle(string? series, int? season, int? number, string? name, string expected) =>
        TitleSummary.EpisodePageTitle(series, new Episode { SeasonNumber = season, Number = number, Name = name }).Should().Be(expected);

    [TestCase("Heat", "1995-12-15", "1995", "Heat (1995)", TestName = "The release year")]
    [TestCase("Heat", null, "1995", "Heat (1995)", TestName = "The year TheTVDB lists")]
    [TestCase("Heat", null, null, "Heat", TestName = "No year")]
    [TestCase("Heat (1995)", "1995-12-15", null, "Heat (1995)", TestName = "The year already in the name")]
    [TestCase("1917", "2019-12-25", null, "1917 (2019)", TestName = "A name that is a year")]
    public void MoviePageTitle_Should_NameTheMovie_AndItsYear(string name, string? released, string? year, string expected) =>
        TitleSummary.MoviePageTitle(new MovieAggregate { Name = name, Year = year, ReleaseDate = released is null ? null : DateOnly.Parse(released) })
            .Should().Be(expected);
}
