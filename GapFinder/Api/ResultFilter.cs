using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GapFinder.Data;

namespace GapFinder.Api
{
    /// <summary>Filters of the page for the export.</summary>
    public class ExportFilter
    {
        public string Query { get; set; }
        public string Status { get; set; }
        public bool IncludeSpecials { get; set; }
        public bool IncludeUnaired { get; set; }
        public bool IncludeIgnored { get; set; }
        public bool OnlyFullSeasons { get; set; }
        public HashSet<string> UpcomingSeriesIds { get; set; } = new HashSet<string>();
    }

    /// <summary>
    /// Filter rules of the export. Must match buildSeriesView/buildMoviesView in gapfinder-app.js, so the export
    /// contains exactly what the page shows with the same switches.
    /// </summary>
    public static class ResultFilter
    {
        /// <summary>No date, or a date from tomorrow on (server-local today) = not aired/released yet.</summary>
        public static bool IsReleased(DateTimeOffset? premiereDate) => IsReleased(premiereDate, CalendarDate.Today);

        public static bool IsReleased(DateTimeOffset? premiereDate, DateTime today)
        {
            return premiereDate.HasValue && CalendarDate.Of(premiereDate.Value) <= today.Date;
        }

        /// <summary>Aired: a date today or earlier, or no date but assumed aired (see SeriesScanner.MarkAssumedAired).</summary>
        public static bool IsAired(MissingEpisode episode) => IsReleased(episode.PremiereDate) || episode.AssumedAired;

        /// <summary>
        /// Copy of the series with only the missing episodes shown on the page; series without any are dropped, also
        /// those with only upcoming episodes. Must match buildSeriesView in gapfinder-app.js.
        /// </summary>
        public static List<SeriesResult> FilterSeries(SeriesResults results, HashSet<string> ignored, ExportFilter filter)
        {
            var list = new List<SeriesResult>();
            foreach (var s in results.Series ?? new List<SeriesResult>())
            {
                if (!string.IsNullOrEmpty(filter.Status) && !string.Equals(s.Status, filter.Status, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var seriesMatches = Matches(s.Name, filter.Query);
                var showUpcoming = !filter.IncludeUnaired && filter.UpcomingSeriesIds.Contains(s.Id ?? string.Empty);
                var seasons = new List<SeasonResult>();
                var hasMissing = false;
                foreach (var season in s.Seasons ?? new List<SeasonResult>())
                {
                    var candidates = (season.Missing ?? new List<MissingEpisode>())
                        .Where(e => seriesMatches || Matches(e.Name, filter.Query) || Matches(FormatCode(e), filter.Query)).ToList();
                    var missing = candidates.Where(e => IsEpisodeVisible(s, e, ignored, filter.IncludeSpecials, filter.IncludeUnaired, filter.IncludeIgnored)).ToList();
                    if (filter.OnlyFullSeasons && (season.PresentCount > 0 || missing.Count == 0))
                    {
                        continue;
                    }
                    hasMissing |= missing.Count > 0;
                    var shown = showUpcoming
                        ? candidates.Where(e => IsEpisodeVisible(s, e, ignored, filter.IncludeSpecials, true, filter.IncludeIgnored)).ToList()
                        : missing;
                    if (shown.Count > 0)
                    {
                        seasons.Add(new SeasonResult { SeasonNumber = season.SeasonNumber, PresentCount = season.PresentCount, Missing = shown });
                    }
                }

                if (hasMissing)
                {
                    list.Add(new SeriesResult
                    {
                        Id = s.Id,
                        Name = s.Name,
                        Year = s.Year,
                        Status = s.Status,
                        LibraryName = s.LibraryName,
                        ProviderIds = s.ProviderIds,
                        Seasons = seasons
                    });
                }
            }
            return list;
        }

        /// <summary>
        /// Copy of the collections with only the missing movies shown on the page. Collections without a movie that
        /// really belongs to them on TMDB (or was accepted as assignment) are hidden. Must match buildMoviesView in
        /// gapfinder-app.js.
        /// </summary>
        public static List<CollectionResult> FilterMovies(MovieResults results, HashSet<string> ignored, ExportFilter filter)
        {
            var list = new List<CollectionResult>();
            foreach (var c in results.Collections ?? new List<CollectionResult>())
            {
                var present = PresentWithAccepted(c, ignored);
                if (c.RemovedFromTmdb || present.Count == 0)
                {
                    continue;
                }
                var collectionMatches = Matches(c.Name, filter.Query) || present.Any(p => Matches(p.Name, filter.Query));
                var missing = (c.Missing ?? new List<MissingMovie>())
                    .Where(m => (collectionMatches || Matches(m.Name, filter.Query)) && IsMovieVisible(c, m, ignored, filter.IncludeUnaired, filter.IncludeIgnored))
                    .ToList();
                if (missing.Count > 0)
                {
                    list.Add(new CollectionResult { TmdbId = c.TmdbId, Name = c.Name, Present = present, Missing = missing });
                }
            }
            return list;
        }

        /// <summary>Text filter: contained, ignoring case; an empty query matches everything.</summary>
        private static bool Matches(string text, string query) =>
            string.IsNullOrEmpty(query) || (text != null && text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>"S01E02" or "S01E02-E03".</summary>
        public static string FormatCode(MissingEpisode e)
        {
            var code = string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", e.SeasonNumber, e.EpisodeNumber);
            if (e.EpisodeNumberEnd.HasValue && e.EpisodeNumberEnd.Value > e.EpisodeNumber)
            {
                code += string.Format(CultureInfo.InvariantCulture, "-E{0:00}", e.EpisodeNumberEnd.Value);
            }
            return code;
        }

        public static bool IsEpisodeVisible(SeriesResult series, MissingEpisode episode, HashSet<string> ignored, bool includeSpecials, bool includeUnaired, bool includeIgnored)
        {
            if (!includeSpecials && episode.SeasonNumber == 0)
            {
                return false;
            }
            if (!includeUnaired && !IsAired(episode))
            {
                return false;
            }
            return includeIgnored || !IsEpisodeIgnored(series, episode, ignored);
        }

        public static bool IsEpisodeIgnored(SeriesResult series, MissingEpisode episode, HashSet<string> ignored)
        {
            return ignored.Contains(IgnoreKeys.Series(series.Id))
                || ignored.Contains(IgnoreKeys.Season(series.Id, episode.SeasonNumber))
                || ignored.Contains(IgnoreKeys.Episode(series.Id, episode.SeasonNumber, episode.EpisodeNumber));
        }

        public static bool IsMovieVisible(CollectionResult collection, MissingMovie movie, HashSet<string> ignored, bool includeUnreleased, bool includeIgnored)
        {
            if (!includeUnreleased && !IsReleased(movie.PremiereDate))
            {
                return false;
            }
            return includeIgnored || !IsMovieIgnored(collection, movie, ignored);
        }

        /// <summary>
        /// Present movies of the collection including accepted assignments (ignored "wrongly assigned" entries).
        /// Must match presentWithAccepted in gapfinder-app.js.
        /// </summary>
        public static List<PresentMovie> PresentWithAccepted(CollectionResult collection, HashSet<string> ignored)
        {
            var list = new List<PresentMovie>(collection.Present ?? new List<PresentMovie>());
            foreach (var movie in collection.WronglyAssigned ?? new List<PresentMovie>())
            {
                if (ignored.Contains(IgnoreKeys.Assignment(movie.Id, collection.TmdbId)))
                {
                    list.Add(movie);
                }
            }
            return list;
        }

        public static bool IsMovieIgnored(CollectionResult collection, MissingMovie movie, HashSet<string> ignored)
        {
            return ignored.Contains(IgnoreKeys.Collection(collection.TmdbId))
                || (!string.IsNullOrEmpty(movie.TmdbId) && ignored.Contains(IgnoreKeys.Movie(movie.TmdbId)));
        }
    }
}
