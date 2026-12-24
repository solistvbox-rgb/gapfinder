using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace GapFinder.Data
{
    /// <summary>
    /// Reads/writes the search results and the ignore list as JSON in the plugin data folder. Results are also
    /// kept in memory so filtering/paging on the page does not re-read the file. All access uses one lock.
    /// </summary>
    public class ResultStore
    {
        private static readonly object Sync = new object();
        private static SeriesResults _seriesCache;
        private static MovieResults _movieCache;

        private readonly IJsonSerializer _json;
        private readonly GapFinderLogger _logger;

        public ResultStore(IJsonSerializer json, GapFinderLogger logger)
        {
            _json = json;
            _logger = logger;
        }

        /// <summary>The serializer, also used for the provider cache file.</summary>
        public IJsonSerializer Json => _json;

        public SeriesResults LoadSeries()
        {
            lock (Sync)
            {
                if (_seriesCache == null)
                {
                    _seriesCache = Read<SeriesResults>(Plugin.Instance.SeriesResultsFilePath) ?? new SeriesResults();
                    CalendarDate.NormalizeDates(_seriesCache);
                }
                return _seriesCache;
            }
        }

        public void SaveSeries(SeriesResults results)
        {
            lock (Sync)
            {
                Write(Plugin.Instance.SeriesResultsFilePath, results);
                _seriesCache = results;
            }
        }

        public MovieResults LoadMovies()
        {
            lock (Sync)
            {
                if (_movieCache == null)
                {
                    _movieCache = Read<MovieResults>(Plugin.Instance.MovieResultsFilePath) ?? new MovieResults();
                    CalendarDate.NormalizeDates(_movieCache);
                }
                return _movieCache;
            }
        }

        public void SaveMovies(MovieResults results)
        {
            lock (Sync)
            {
                Write(Plugin.Instance.MovieResultsFilePath, results);
                _movieCache = results;
            }
        }

        /// <summary>Deletes the saved results of both tabs; the ignore list is kept.</summary>
        public void ClearResults()
        {
            lock (Sync)
            {
                foreach (var path in new[] { Plugin.Instance.SeriesResultsFilePath, Plugin.Instance.MovieResultsFilePath })
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                _seriesCache = new SeriesResults();
                _movieCache = new MovieResults();
            }
        }

        /// <summary>
        /// After "Remove from collection": remove the movie from the wrong assignments of this collection, so the
        /// page no longer shows it without a new search.
        /// </summary>
        public void RemoveWrongAssignment(string movieId, string collectionTmdbId)
        {
            lock (Sync)
            {
                ChangeCollection(collectionTmdbId, c => Copy(c, c.Present,
                    c.WronglyAssigned?.Where(m => !string.Equals(m.Id, movieId, StringComparison.OrdinalIgnoreCase)).ToList()));
            }
        }

        /// <summary>
        /// After cleaning up a collection deleted on TMDB: remove the cleaned movies from it; if none are left, the
        /// collection is dropped from the result.
        /// </summary>
        public void RemoveCollectionMovies(string collectionTmdbId, IEnumerable<string> movieIds)
        {
            var ids = new HashSet<string>(movieIds.Where(id => id != null), StringComparer.OrdinalIgnoreCase);
            lock (Sync)
            {
                ChangeCollection(collectionTmdbId, c =>
                {
                    var present = c.Present?.Where(m => !ids.Contains(m.Id)).ToList();
                    return c.RemovedFromTmdb && (present == null || present.Count == 0) ? null : Copy(c, present, c.WronglyAssigned);
                });
            }
        }

        /// <summary>
        /// Saves a changed copy (change returns null = drop the collection). The loaded results are never modified:
        /// other requests may be sending them to a page at the same time, outside the lock.
        /// </summary>
        private void ChangeCollection(string tmdbId, Func<CollectionResult, CollectionResult> change)
        {
            var results = LoadMovies();
            var old = results.Collections ?? new List<CollectionResult>();
            if (!old.Any(c => string.Equals(c.TmdbId, tmdbId, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            SaveMovies(new MovieResults
            {
                ScanDateUtc = results.ScanDateUtc,
                LibraryNames = results.LibraryNames,
                Warnings = results.Warnings,
                Collections = old.Select(c => string.Equals(c.TmdbId, tmdbId, StringComparison.OrdinalIgnoreCase) ? change(c) : c).Where(c => c != null).ToList()
            });
        }

        private static CollectionResult Copy(CollectionResult c, List<PresentMovie> present, List<PresentMovie> wronglyAssigned) => new CollectionResult
        {
            TmdbId = c.TmdbId,
            Name = c.Name,
            Error = c.Error,
            RemovedFromTmdb = c.RemovedFromTmdb,
            Present = present,
            Missing = c.Missing,
            WronglyAssigned = wronglyAssigned
        };

        public HashSet<string> LoadIgnored()
        {
            lock (Sync)
            {
                var list = Read<IgnoreList>(Plugin.Instance.IgnoreListFilePath) ?? new IgnoreList();
                return new HashSet<string>(list.Keys ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            }
        }

        public HashSet<string> SetIgnored(IEnumerable<string> keys, bool ignore)
        {
            lock (Sync)
            {
                var set = LoadIgnoredForUpdate();
                foreach (var key in keys)
                {
                    if (ignore)
                    {
                        set.Add(key);
                    }
                    else
                    {
                        set.Remove(key);
                    }
                }
                Write(Plugin.Instance.IgnoreListFilePath, new IgnoreList { Keys = new List<string>(set) });
                return set;
            }
        }

        /// <summary>
        /// Like LoadIgnored, but never treats an unreadable file as an empty list - saving would then delete all
        /// ignored entries. Locked file: nothing is changed. Damaged file: it is kept as a copy, then a new list starts.
        /// </summary>
        private HashSet<string> LoadIgnoredForUpdate()
        {
            var path = Plugin.Instance.IgnoreListFilePath;
            IgnoreList list = null;
            if (File.Exists(path))
            {
                try
                {
                    // Read first: tells "locked/no access" apart from "damaged content", whatever the serializer throws.
                    File.ReadAllBytes(path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.Error("[GapFinder] Could not read {0}: {1}", path, ex.Message);
                    throw new ArgumentException("The ignore list cannot be read at the moment - nothing was changed. Please try again.");
                }
                try
                {
                    list = _json.DeserializeFromFile<IgnoreList>(path);
                }
                catch (Exception ex) when (!(ex is IOException) && !(ex is UnauthorizedAccessException))
                {
                    _logger.Error("[GapFinder] Could not read {0}: {1}", path, ex.Message);
                }
                if (list?.Keys == null)
                {
                    var copy = path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
                    File.Copy(path, copy);
                    _logger.Warn("[GapFinder] The ignore list is damaged and starts empty; the old file was kept as {0}.", copy);
                }
            }
            return new HashSet<string>(list?.Keys ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        }

        private T Read<T>(string path) where T : class
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }
                return _json.DeserializeFromFile<T>(path);
            }
            catch (Exception ex)
            {
                _logger.Error("[GapFinder] Could not read {0}: {1}", path, ex.Message);
                return null;
            }
        }

        // Write a temp file and replace afterwards, so a crash while writing never leaves half a JSON file. The data
        // folder is created only here (see Plugin.DataFolder); nothing is written during/after an uninstall.
        private void Write(string path, object value)
        {
            if (Plugin.IsUninstalling)
            {
                _logger.Info("[GapFinder] The plugin is being uninstalled - {0} is not saved.", path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + ".tmp";
            _json.SerializeToFile(value, tmp);
            ReplaceFile(tmp, path);
        }

        /// <summary>
        /// Replaces path by tmp in one step, so a crash never leaves neither file. File systems without that function
        /// (some network shares) fall back to delete and move.
        /// </summary>
        internal static void ReplaceFile(string tmp, string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tmp, path, null);
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is PlatformNotSupportedException) && File.Exists(tmp))
                {
                    File.Delete(path);
                }
            }
            File.Move(tmp, path);
        }
    }
}
