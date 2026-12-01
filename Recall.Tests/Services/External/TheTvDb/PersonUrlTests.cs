using AwesomeAssertions;
using Recall.Web.Domain.TheTvDb;
using Recall.Web.Infrastructure.External.TheTvDb.Dto.Common;
using Recall.Web.Mappings;
using Recall.Web.Services.External.TheTvDb;

namespace Recall.Tests.Services.External.TheTvDb;

[TestFixture]
public sealed class PersonUrlTests
{
    private const string Lamas = "https://thetvdb.com/people/261868-lorenzo-lamas";

    [TestCase("261868-lorenzo-lamas", Lamas, TestName = "A movie credit's bare slug")]
    [TestCase(" 261868-lorenzo-lamas ", Lamas, TestName = "With space around it")]
    [TestCase("/people/261868-lorenzo-lamas", Lamas, TestName = "A rooted path")]
    [TestCase("people/261868-lorenzo-lamas/", Lamas, TestName = "A path")]
    [TestCase("261868", "https://thetvdb.com/people/261868", TestName = "An id alone")]
    [TestCase(Lamas, Lamas, TestName = "A series credit's whole link")]
    [TestCase("http://thetvdb.com/people/1-a", "http://thetvdb.com/people/1-a", TestName = "A whole link over http")]
    public void ALinkToAPerson_Should_BecomeAbsolute(string url, string expected) =>
        PersonUrl.Normalize(url).Should().Be(expected);

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    [TestCase("lorenzo-lamas")]
    [TestCase("javascript:alert(1)")]
    [TestCase("261868-x:y")]
    [TestCase("261868-a/../../b")]
    [TestCase("//evil.example/261868-a")]
    [TestCase("261868-a?b=c")]
    public void AnythingElse_Should_BeNoLink(string? url) => PersonUrl.Normalize(url).Should().BeNull();

    [Test]
    public void ACredit_Should_BeNormalized_WhenMapped_AndWhenReadFromAnOldRow()
    {
        new CharacterDataDto { Id = 1, Url = "261868-lorenzo-lamas" }.ToDomain().Url.Should().Be(Lamas);

        Character[] old = [new() { Id = 1, Url = "261868-lorenzo-lamas" }];
        new MovieAggregate { Characters = old }.WithNormalizedImages().Characters.Single().Url.Should().Be(Lamas);
        new SeriesAggregate { Characters = old }.WithNormalizedImages().Characters.Single().Url.Should().Be(Lamas);
        new Episode { Characters = old }.WithNormalizedImages().Characters.Single().Url.Should().Be(Lamas);
    }
}
