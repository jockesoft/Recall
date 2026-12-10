using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Recall.Web.Services.External.Omdb;

namespace Recall.Tests.Pipeline;

/// <summary>
/// A Details address whose id is not a number matches no page: 404 from routing
/// (<c>{id:int}</c>), before any handler and without asking TheTVDB or OMDb.
/// The old person links crawlers were sent to ("/Movies/Details/261868-lorenzo-lamas")
/// are a 301 to TheTVDB instead (<c>OldPersonLinkRedirectPipelineTests</c>);
/// anything near them stays a 404.
/// </summary>
[TestFixture]
public sealed class DetailsIdPipelineTests
{
    private readonly Mock<IOmdbApiClient> _omdb = new(MockBehavior.Strict);
    private RecallWebApplicationFactory _baseFactory = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void StartApplication()
    {
        _baseFactory = new RecallWebApplicationFactory(strictTheTvDb: true);
        _factory = _baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => _omdb.Object)));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [OneTimeTearDown]
    public void StopApplication()
    {
        _client.Dispose();
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    [Test, Combinatorial]
    public async Task ANonNumericId_Should_Be404_WithoutAskingTheTvDbOrOmdb(
        [Values("Movies", "Series", "Episodes")] string title,
        [Values("261868-Lorenzo-Lamas", "lorenzo-lamas", "261868.5", "99999999999999")] string id)
    {
        _baseFactory.TheTvDb.Invocations.Clear();
        _baseFactory.TheTvDbApi.Invocations.Clear();

        var response = await _client.GetAsync($"/{title}/Details/{id}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _baseFactory.TheTvDb.Invocations.Should().BeEmpty();
        _baseFactory.TheTvDbApi.Invocations.Should().BeEmpty();
        _omdb.Invocations.Should().BeEmpty();
    }
}
