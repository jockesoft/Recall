using Recall.Web.Domain.TheTvDb;
using Recall.Web.Infrastructure.External.TheTvDb.Dto.Common;
using Recall.Web.Infrastructure.External.TheTvDb.Dto.Series;
using Recall.Web.Services.External.TheTvDb;

namespace Recall.Web.Mappings;

public static class SeriesDataDtoMappings
{
    /// <summary>
    /// The version of <see cref="ToAggregate"/>'s output, stored with every
    /// cached series row (<c>cached_series_aggregate.mapping_version</c>).
    /// <b>Bump it when the mapping starts keeping a field that already-cached
    /// rows lack</b>: the hourly refresh job then brings rows below the current
    /// version up to date first, ahead of its age-based refreshes, instead of
    /// leaving them for their turn up to 30 days away.
    /// <list type="bullet">
    /// <item>1 (2026-10-02): <see cref="SeriesAggregate.Genres"/>.</item>
    /// </list>
    /// <see cref="SeriesAggregate.Network"/> (2026-11-23) was added without a
    /// bump on purpose: it is a nicety on Series Details, and a backfill would
    /// hold back the job's 12-hour refreshes of continuing series for hours;
    /// it fills in as rows refresh on their normal schedule.
    /// </summary>
    public const int AggregateVersion = 1;

    // TheTVDB artwork type id of a series' 16:9 background ("fanart").
    private const int SeriesBackgroundArtworkType = 3;

    /// <summary>
    /// The best-scored background, as its thumbnail (the full image is 1920
    /// wide, far more than a card needs) or the full image when there is none.
    /// </summary>
    private static string? PickBackground(IReadOnlyList<ArtworkDto>? artworks) =>
        (artworks ?? [])
            .Where(a => a.Type == SeriesBackgroundArtworkType)
            .OrderByDescending(a => a.Score ?? 0)
            .ThenBy(a => a.Id)
            .Select(a => !string.IsNullOrWhiteSpace(a.Thumbnail) ? a.Thumbnail : a.Image)
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));

    /// <summary>The language Recall shows, as TheTVDB names it: what the client asks translations for.</summary>
    public const string EnglishLanguage = "eng";

    /// <summary>
    /// The overview to show when the English translation has none (it failed,
    /// timed out, or is blank): the record's own, which is in the series'
    /// original language, so only when that language is English. A series in
    /// another language shows no overview rather than one the viewer may not
    /// read.
    /// </summary>
    private static string? OriginalOverviewIfEnglish(SeriesDataDto dto) =>
        string.Equals(dto.OriginalLanguage?.Trim(), EnglishLanguage, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(dto.Overview)
            ? dto.Overview.Trim()
            : null;

    public static SeriesAggregate ToAggregate(
        this SeriesDataDto dto,
        SeriesTranslationDataDto? translation = null,
        IReadOnlyList<EpisodeDto>? episodes = null)
    {
        var translatedName = translation?.Name?.Trim();
        var translatedOverview = translation?.Overview?.Trim();

        // The caller's list when it gives one (the API client passes the
        // episodes with their translated names); otherwise the record's own.
        IReadOnlyList<EpisodeDto> episodesSource = episodes ?? dto.Episodes ?? [];

        var characters = (dto.Characters is { Count: > 0 })
            ? dto.Characters
            : [];
        
        var remoteIds = (dto.RemoteIds is { Count: > 0 })
            ? dto.RemoteIds
            : [];
        
        return new SeriesAggregate
        {
            TvdbId = dto.Id,
            Name = !string.IsNullOrWhiteSpace(translatedName) ? translatedName : (dto.Name ?? string.Empty),
            Overview = !string.IsNullOrWhiteSpace(translatedOverview) ? translatedOverview : OriginalOverviewIfEnglish(dto),
            Slug = dto.Slug,
            ImageUrl = ArtworkUrl.Normalize(dto.Image),
            BackgroundUrl = ArtworkUrl.Normalize(PickBackground(dto.Artworks)),
            FirstAired = ParseDateOnly(dto.FirstAired),
            LastAired = ParseDateOnly(dto.LastAired),
            NextAired = ParseDateOnly(dto.NextAired),
            OriginalCountry = dto.OriginalCountry,
            OriginalLanguage = dto.OriginalLanguage,
            Network = NullIfBlank(dto.OriginalNetwork?.Name) ?? NullIfBlank(dto.LatestNetwork?.Name),
            Score = dto.Score,
            Year = dto.Year,
            AirsTime = dto.AirsTime,
            AverageRuntimeMinutes = dto.AverageRuntime,
            Status = dto.Status is null
                ? null
                : new SeriesStatus
                {
                    Id = dto.Status.Id,
                    Name = dto.Status.Name,
                    KeepUpdated = dto.Status.KeepUpdated,
                    RecordType = dto.Status.RecordType
                },
            Aliases = (dto.Aliases ?? [])
                .Select(a => a.Name?.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            Genres = (dto.Genres ?? [])
                .Select(g => g.Name?.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            Seasons = BuildDistinctSeasonSummaries(dto, episodesSource),
            Episodes = BuildEpisodeSummaries(episodesSource),
            Characters = BuildCharacters(characters),
            RemoteIds = remoteIds
                .Where(r => !string.IsNullOrWhiteSpace(r.SourceName) && !string.IsNullOrWhiteSpace(r.Id))
                .Select(r => new SeriesRemoteId
                {
                    SourceName = r.SourceName!,
                    Id = r.Id!
                })
                .ToArray()
        };
    }

    private static IReadOnlyList<SeasonSummary> BuildDistinctSeasonSummaries(
        SeriesDataDto dto,
        IReadOnlyList<EpisodeDto> episodesSource)
    {
        var fromTopLevel = (dto.Seasons ?? new List<SeasonDto>())
            .Where(s => s.Id.HasValue)
            .GroupBy(s => s.Id!.Value)
            .Select(g => g.First())
            .ToList();

        IEnumerable<SeasonDto> source = fromTopLevel.Count > 0
            ? fromTopLevel
            : episodesSource
                .SelectMany(e => e.Seasons ?? new List<SeasonDto>())
                .Where(s => s.Id.HasValue)
                .GroupBy(s => s.Id!.Value)
                .Select(g => g.First());

        return source
            .Select(s => new SeasonSummary
            {
                Id = s.Id!.Value,
                Number = s.Number,
                Name = string.IsNullOrWhiteSpace(s.Name) ? $"Season {s.Number}" : s.Name!,
                ImageUrl = ArtworkUrl.Normalize(s.Image),
                Year = s.Year,
                TypeName = s.Type?.Name ?? s.Type?.Type,
                Studios = (s.Companies?.Studio ?? [])
                    .Select(c => c.Name?.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                Networks = (s.Companies?.Network ?? [])
                    .Select(c => c.Name?.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            })
            .OrderBy(s => s.Number ?? int.MaxValue)
            .ThenBy(s => s.Id)
            .ToArray();
    }

    private static IReadOnlyList<EpisodeSummary> BuildEpisodeSummaries(IReadOnlyList<EpisodeDto> episodes)
    {
        return episodes
            .Where(e => e.Id.HasValue)
            .GroupBy(e => e.Id!.Value)
            .Select(g => g.First())
            .Select(e => new EpisodeSummary
            {
                Id = e.Id!.Value,
                SeasonNumber = e.SeasonNumber,
                EpisodeNumber = e.Number,
                Name = string.IsNullOrWhiteSpace(e.Name) ? $"Episode {e.Number}" : e.Name!,
                Overview = e.Overview,
                Image = ArtworkUrl.Normalize(e.Image),
                Aired = ParseDateOnly(e.Aired),
                RuntimeMinutes = e.Runtime,
                IsMovie = e.IsMovie.HasValue ? e.IsMovie.Value != 0 : null,
                FinaleType = e.FinaleType
            })
            .OrderBy(e => e.SeasonNumber ?? int.MaxValue)
            .ThenBy(e => e.EpisodeNumber ?? int.MaxValue)
            .ThenBy(e => e.Id)
            .ToArray();
    }

    private static Character[] BuildCharacters(IReadOnlyList<CharacterDataDto> characters)
    {
        return characters
            .Where(c => c.Id != 0)
            .GroupBy(c => c.Id)
            .Select(g => g.First())
            .Select(c => new Character()
            {
                EpisodeId = c.EpisodeId,
                Id = c.Id,
                Image = ArtworkUrl.Normalize(c.Image),
                IsFeatured = c.IsFeatured ?? false,
                MovieId = c.MovieId,
                Name = c.Name,
                PeopleId = c.PeopleId,
                PeopleType = c.PeopleType,
                PersonName = c.PersonName,
                PersonImageUrl  = ArtworkUrl.Normalize(c.PersonImgUrl),
                SeriesId = c.SeriesId,
                Sort = c.Sort,
                Type = c.Type,
                Url = PersonUrl.Normalize(c.Url)
            })
            .OrderBy(c => c.Id)
            .ThenBy(c => c.IsFeatured)
            .ThenBy(c => c.PersonName ?? string.Empty)
            .ToArray();
    }
    
    public static Character ToDomain(this CharacterDataDto dto)
    {
        return new Character
        {
            Id = dto.Id,
            Name = dto.Name,
            Image = ArtworkUrl.Normalize(dto.Image),
            IsFeatured = dto.IsFeatured ?? false,
            PeopleId = dto.PeopleId,
            PersonName = dto.PersonName,
            PersonImageUrl = ArtworkUrl.Normalize(dto.PersonImgUrl),
            PeopleType = dto.PeopleType,
            Type = dto.Type,
            Sort = dto.Sort,
            Url = PersonUrl.Normalize(dto.Url),

            Aliases = dto.Aliases?
                .Select(a => new CharacterAlias
                {
                    Language = a.Language,
                    Name = a.Name
                })
                .ToList() ?? [],

            NameTranslations = dto.NameTranslations ?? [],
            OverviewTranslations = dto.OverviewTranslations ?? [],

            EpisodeId = dto.EpisodeId,
            Episode = dto.Episode?.ToDomainRelatedItem(),

            MovieId = dto.MovieId,
            Movie = dto.Movie?.ToDomainRelatedItem(),

            SeriesId = dto.SeriesId,
            Series = dto.Series?.ToDomainRelatedItem(),

            TagOptions = dto.TagOptions?
                .Select(t => new CharacterTagOption
                {
                    Id = t.Id,
                    HelpText = t.HelpText,
                    Name = t.Name,
                    Tag = t.Tag,
                    TagName = t.TagName
                })
                .ToList() ?? new List<CharacterTagOption>()
        };
    }

    private static RelatedItem ToDomainRelatedItem(this CharacterRelatedItemDto dto)
    {
        return new RelatedItem
        {
            Name = dto.Name,
            Image = ArtworkUrl.Normalize(dto.Image),
            Year = dto.Year
        };
    }
    
    private static DateOnly? ParseDateOnly(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return DateOnly.TryParse(value, out var date) ? date : null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
