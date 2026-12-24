using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using GapFinder.Api;
using GapFinder.Arr;
using GapFinder.Data;
using GapFinder.Scanning;
using NSubstitute;
using Xunit;

namespace GapFinder.Tests
{
    public class AuditFixTests : IDisposable
    {
        private readonly TestEnv _env = new TestEnv();
        private readonly GapFinderLogger _logger = new GapFinderLogger(TestEnv.Logs());

        public void Dispose() => _env.Dispose();

        private ResultStore Store() => new ResultStore(TestJson.Create(), _logger);

        // --- Search ---

        [Fact]
        public async Task Error_while_reading_libraries_ends_the_search()
        {
            var libraries = Substitute.For<ILibraryManager>();
            libraries.GetVirtualFolders().Returns(_ => throw new InvalidOperationException("db error"));
            Assert.True(ScanManager.TryStart(new ScanManager.ScanRequest { ScanSeries = true }, libraries, Substitute.For<IProviderManager>(), Substitute.For<IFileSystem>(), Store(), _logger));
            for (var i = 0; i < 100 && ScanManager.GetStatus().IsRunning; i++)
            {
                await Task.Delay(50);
            }
            Assert.False(ScanManager.GetStatus().IsRunning);
            Assert.Equal("db error", ScanManager.GetStatus().LastError);
        }

        [Fact]
        public void Only_a_selection_without_suitable_library_skips_a_part()
        {
            var movies = new List<LibraryInfo> { new LibraryInfo { Id = "1", CollectionType = "movies" } };
            Assert.False(ScanManager.HasSuitableLibrary(new[] { "1" }, movies, LibraryHelper.CanContainSeries));
            Assert.True(ScanManager.HasSuitableLibrary(new[] { "1" }, movies, LibraryHelper.CanContainMovies));
            Assert.True(ScanManager.HasSuitableLibrary(new string[0], movies, LibraryHelper.CanContainSeries));
        }

        // --- Ignore list ---

        [Fact]
        public void Locked_ignore_list_is_not_overwritten()
        {
            Store().SetIgnored(new[] { "movie:1" }, true);
            using (new FileStream(_env.Plugin.IgnoreListFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Throws<ArgumentException>(() => Store().SetIgnored(new[] { "movie:2" }, true));
            }
            Assert.Equal(new[] { "movie:1", "movie:2" }, Store().SetIgnored(new[] { "movie:2" }, true).OrderBy(k => k));
        }

        [Fact]
        public void Damaged_ignore_list_is_kept_as_copy()
        {
            Store().SetIgnored(new[] { "movie:1" }, true);
            File.WriteAllText(_env.Plugin.IgnoreListFilePath, "{\"Keys\":[\"movie:1\",");
            Assert.Equal(new[] { "movie:2" }, Store().SetIgnored(new[] { "movie:2" }, true));
            var copy = Directory.GetFiles(_env.Plugin.DataFolder, "*.damaged-*").Single();
            Assert.Contains("movie:1", File.ReadAllText(copy));
        }

        [Fact]
        public void Removing_entries_never_modifies_loaded_results()
        {
            var store = Store();
            store.SaveMovies(new MovieResults { Collections = new List<CollectionResult>
            {
                new CollectionResult { TmdbId = "9", Name = "A", WronglyAssigned = new List<PresentMovie> { new PresentMovie { Id = "1" }, new PresentMovie { Id = "2" } } },
                new CollectionResult { TmdbId = "8", RemovedFromTmdb = true, Present = new List<PresentMovie> { new PresentMovie { Id = "3" }, new PresentMovie { Id = "4" } } }
            } });
            var loaded = store.LoadMovies();
            store.RemoveWrongAssignment("1", "9");
            store.RemoveCollectionMovies("8", new[] { "3" });
            Assert.Equal(2, loaded.Collections[0].WronglyAssigned.Count);
            Assert.Equal(2, loaded.Collections[1].Present.Count);
            Assert.Equal("2", store.LoadMovies().Collections[0].WronglyAssigned.Single().Id);
            Assert.Equal("4", store.LoadMovies().Collections[1].Present.Single().Id);
            store.RemoveCollectionMovies("8", new[] { "4" });
            Assert.Equal("9", store.LoadMovies().Collections.Single().TmdbId);
            Assert.Empty(Directory.GetFiles(_env.Plugin.DataFolder, "*.tmp"));
        }

        [Fact]
        public async Task Failed_search_keeps_fetched_answers_and_blocks_remove_while_running()
        {
            var release = new ManualResetEventSlim();
            var libraries = Substitute.For<ILibraryManager>();
            libraries.GetVirtualFolders().Returns(_ => { release.Wait(5000); throw new InvalidOperationException("db error"); });
            ScanManager.TryStart(new ScanManager.ScanRequest { ScanMovies = true }, libraries, Substitute.For<IProviderManager>(), Substitute.For<IFileSystem>(), Store(), _logger);
            var error = Assert.Throws<ArgumentException>(() => Service().Post(new RemoveMovieFromCollection { MovieId = "1", CollectionTmdbId = "9" }));
            Assert.Contains("search is running", error.Message);
            Assert.Throws<ArgumentException>(() => Service().Post(new RemoveRemovedCollection { CollectionTmdbId = "9" }));
            release.Set();
            for (var i = 0; i < 100 && ScanManager.GetStatus().IsRunning; i++) { await Task.Delay(50); }

            // Past the library list: the search fails while collecting, after the cache was loaded.
            Assert.False(File.Exists(_env.Plugin.ProviderCacheFilePath));
            libraries = Substitute.For<ILibraryManager>();
            libraries.GetVirtualFolders().Returns(new List<VirtualFolderInfo>());
            libraries.GetItemList(Arg.Any<MediaBrowser.Controller.Entities.InternalItemsQuery>()).Returns(_ => throw new InvalidOperationException("later"));
            Assert.True(ScanManager.TryStart(new ScanManager.ScanRequest { ScanMovies = true }, libraries, Substitute.For<IProviderManager>(), Substitute.For<IFileSystem>(), Store(), _logger));
            for (var i = 0; i < 100 && ScanManager.GetStatus().IsRunning; i++) { await Task.Delay(50); }
            Assert.Equal("later", ScanManager.GetStatus().LastError);
            Assert.True(File.Exists(_env.Plugin.ProviderCacheFilePath));
        }

        // --- Movies with only an IMDb id ---

        [Theory]
        [InlineData(null, "Local", 2001, 0)]      // TMDB's parts without IMDb ids: same title and year
        [InlineData(null, "Other title", 2001, 1)] // not comparable: present, but the part stays listed
        [InlineData("tt1", "Other title", 1999, 0)]
        public async Task Movie_with_only_an_imdb_id_is_present_and_not_wrong(string partImdb, string partName, int partYear, int missing)
        {
            var movie = new Movie { Name = "Local", ProductionYear = 2001, InternalId = 5 };
            movie.SetProviderId(MetadataProviders.Imdb, "tt1");
            var libraries = Substitute.For<ILibraryManager>();
            libraries.GetItemList(Arg.Any<MediaBrowser.Controller.Entities.InternalItemsQuery>()).Returns(new MediaBrowser.Controller.Entities.BaseItem[] { movie });
            libraries.GetVirtualFolders().Returns(new List<VirtualFolderInfo>());
            var cache = new ProviderCache(null);
            cache.Collections["9"] = new CachedCollectionParts
            {
                FetchedUtc = DateTime.UtcNow.AddMinutes(-1), Language = "-", LocalMemberIds = new List<string> { "tt1" },
                Parts = new List<CachedPart> { new CachedPart { TmdbId = "100", ImdbId = partImdb, Name = partName, Year = partYear, PremiereDate = Day } }
            };
            var scanner = new MovieCollectionScanner(libraries, Substitute.For<IProviderManager>(), Substitute.For<IFileSystem>(), _logger, cache);
            scanner.CollectMovies(new List<LibraryInfo>());
            var candidate = new MovieCollectionScanner.CollectionCandidate { TmdbId = "9", Name = "C" };
            candidate.LocalMembers.Add(movie);
            var result = (await scanner.ScanAsync(new List<MovieCollectionScanner.CollectionCandidate> { candidate }, 1, (n, e) => { }, CancellationToken.None)).Collections.Single();
            Assert.Null(result.Error);
            Assert.Single(result.Present);
            Assert.Empty(result.WronglyAssigned);
            Assert.Equal(missing, result.Missing.Count);
        }

        // --- Broken connection ---

        [Fact]
        public async Task Broken_answer_is_a_readable_error()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                using (var client = await listener.AcceptTcpClientAsync())
                {
                    var stream = client.GetStream();
                    await stream.ReadAsync(new byte[4096], 0, 4096);
                    var answer = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n{");
                    await stream.WriteAsync(answer, 0, answer.Length);
                }
            });
            try
            {
                await Assert.ThrowsAsync<ArrException>(() => new ArrClient("Radarr", "http://127.0.0.1:" + port, "k", TestJson.Create()).GetAsync<string>("x", CancellationToken.None));
            }
            finally
            {
                listener.Stop();
            }
        }

        // --- NFO ---

        [Fact]
        public void Nfo_that_is_not_utf8_is_unchanged()
        {
            var folder = Path.Combine(_env.Root, "media");
            Directory.CreateDirectory(folder);
            var nfo = Path.Combine(folder, "m.nfo");
            var content = Encoding.Latin1.GetBytes("<movie><title>M\u00fcller</title><set tmdbcolid=\"5\"><name>A</name></set></movie>");
            File.WriteAllBytes(nfo, content);
            var result = new NfoCleaner(Substitute.For<ILibraryMonitor>(), _logger)
                .RemoveCollection(new Movie { Path = Path.Combine(folder, "m.mkv"), IsInMixedFolder = true }, "5", "A").Single();
            Assert.Equal("error", result.Status);
            Assert.Contains("UTF-8", result.Message);
            Assert.Equal(content, File.ReadAllBytes(nfo));
        }

        // --- API key ---

        private GapFinderService Service() => new GapFinderService(
            Substitute.For<ILibraryManager>(), Substitute.For<IProviderManager>(), Substitute.For<IFileSystem>(),
            Substitute.For<ICollectionManager>(), Substitute.For<ILibraryMonitor>(), TestJson.Create(), TestEnv.Logs());

        [Theory]
        [InlineData("http://other:8989", "", false, false)]
        [InlineData("http://NAS:8989/", "", false, true)]
        [InlineData("http://other:8989", "new-key", false, true)]
        [InlineData("http://other:8989", "", true, true)]
        [InlineData("", "", false, true)]
        public void Saved_key_is_not_kept_for_another_address(string url, string key, bool clear, bool accepted)
        {
            var config = _env.Plugin.Configuration;
            config.SonarrUrl = "http://nas:8989";
            config.SonarrApiKey = SecretProtector.Protect("saved-key");
            var request = new SaveOptions { Sonarr = new ArrServiceDto { Mode = "Link", Url = url, ApiKey = key, ClearApiKey = clear }, Radarr = new ArrServiceDto() };
            if (accepted)
            {
                // Only the check: Plugin.SaveConfiguration needs a real Emby server.
                var check = typeof(GapFinderService).GetMethod("RequireKeyForNewAddress", BindingFlags.NonPublic | BindingFlags.Static);
                check.Invoke(null, new object[] { "Sonarr", request.Sonarr, url.TrimEnd('/'), config.SonarrUrl, config.SonarrApiKey });
            }
            else
            {
                Assert.Throws<ArgumentException>(() => Service().Post(request));
                Assert.Equal("http://nas:8989", config.SonarrUrl);
            }
        }

        // --- Sonarr matching ---

        private async Task<(SonarrSearchResult Result, string Monitored)> Search(string sonarrEpisodes, EpisodeRef episode)
        {
            var monitored = string.Empty;
            using (var sonarr = new MockHttp(async ctx =>
            {
                var path = ctx.Request.Url.AbsolutePath;
                if (path.EndsWith("/episode/monitor")) { monitored = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync(); }
                await MockHttp.Json(ctx, path.EndsWith("/series") ? "[{\"id\":1,\"title\":\"S\",\"tvdbId\":42,\"monitored\":true}]" : path.EndsWith("/episode") ? sonarrEpisodes : "{}");
            }))
            {
                _env.Plugin.Configuration.SonarrUrl = sonarr.Url;
                _env.Plugin.Configuration.SonarrSearchNow = false;
                var result = await new ArrActions(TestJson.Create(), _logger)
                    .SearchEpisodesInSonarrAsync(_env.Plugin.Configuration, "k", "42", "S", new List<EpisodeRef> { episode }, CancellationToken.None);
                return (result, monitored);
            }
        }

        private static string Ep(int id, int number, string title, string date) =>
            "{\"id\":" + id + ",\"seasonNumber\":1,\"episodeNumber\":" + number + ",\"title\":\"" + title + "\",\"airDate\":\"" + date + "\"}";

        private static readonly DateTimeOffset Day = new DateTimeOffset(2024, 1, 5, 0, 0, 0, TimeSpan.Zero);

        [Theory]
        [InlineData("Bravo Story", "2024-01-05", 2)]      // another number, exact title
        [InlineData("Bravo Story", "2024-03-05", 1)]      // same title, but clearly another date
        [InlineData("Anderer Titel", "2024-01-05", 1)]    // other language: the number counts
        [InlineData("Alpha Story", "2024-01-05", 1)]
        public async Task Exact_title_wins_over_number_on_the_same_day(string title, string secondDate, int expectedId)
        {
            var (result, monitored) = await Search("[" + Ep(1, 1, "Alpha Story", "2024-01-05") + "," + Ep(2, 2, "Bravo Story", secondDate) + "]",
                new EpisodeRef { SeasonNumber = 1, EpisodeNumber = 1, Name = title, PremiereDate = Day });
            Assert.Equal(1, result.Monitored);
            Assert.Contains("\"episodeIds\":[" + expectedId + "]", monitored);
        }

        [Fact]
        public async Task Second_part_is_not_sent_by_number_when_the_numbering_differs()
        {
            var (result, monitored) = await Search("[" + Ep(1, 1, "Alpha Story", "2024-01-05") + "," + Ep(2, 2, "Other", "2024-01-05") + "," + Ep(3, 3, "Bravo Story", "2024-01-05") + "]",
                new EpisodeRef { SeasonNumber = 1, EpisodeNumber = 1, EpisodeNumberEnd = 2, Name = "Bravo Story", PremiereDate = Day });
            Assert.Contains("\"episodeIds\":[3]", monitored);
            Assert.Single(result.Unmatched);
        }

        // --- Export filters ---

        private static MissingEpisode Missing(int season, int number, string name, int days) =>
            new MissingEpisode { SeasonNumber = season, EpisodeNumber = number, Name = name, PremiereDate = new DateTimeOffset(DateTime.SpecifyKind(CalendarDate.Today.AddDays(days), DateTimeKind.Unspecified), TimeSpan.Zero) };

        private static string Codes(ExportFilter filter)
        {
            var results = new SeriesResults
            {
                Series = new List<SeriesResult>
                {
                    new SeriesResult { Id = "1", Name = "Alpha", Status = "Continuing", Seasons = new List<SeasonResult>
                    {
                        new SeasonResult { SeasonNumber = 1, PresentCount = 3, Missing = new List<MissingEpisode> { Missing(1, 4, "Pilot", -9) } },
                        new SeasonResult { SeasonNumber = 2, PresentCount = 0, Missing = new List<MissingEpisode> { Missing(2, 1, "Return", -5), Missing(2, 2, "Later", 9) } }
                    } },
                    new SeriesResult { Id = "2", Name = "Beta", Status = "Ended", Seasons = new List<SeasonResult>
                    {
                        new SeasonResult { SeasonNumber = 1, PresentCount = 1, Missing = new List<MissingEpisode> { Missing(1, 2, "End", -50) } }
                    } }
                }
            };
            return string.Join(" ", ResultFilter.FilterSeries(results, new HashSet<string>(), filter)
                .SelectMany(s => s.Seasons.SelectMany(x => x.Missing.Select(e => s.Id + ":" + ResultFilter.FormatCode(e)))));
        }

        [Fact]
        public void Export_uses_all_series_filters()
        {
            Assert.Equal("1:S01E04 1:S02E01 2:S01E02", Codes(new ExportFilter()));
            Assert.Equal("2:S01E02", Codes(new ExportFilter { Status = "Ended" }));
            Assert.Equal("1:S02E01", Codes(new ExportFilter { OnlyFullSeasons = true }));
            Assert.Equal("1:S01E04 1:S02E01", Codes(new ExportFilter { Query = "alpha" }));
            Assert.Equal("1:S01E04", Codes(new ExportFilter { Query = "pilot" }));
            Assert.Equal("1:S02E01", Codes(new ExportFilter { Query = "s02e" }));
            Assert.Equal("1:S01E04 1:S02E01 1:S02E02 2:S01E02", Codes(new ExportFilter { UpcomingSeriesIds = new HashSet<string> { "1" } }));
        }

        [Fact]
        public void Export_uses_the_movie_text_filter()
        {
            var old = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var results = new MovieResults
            {
                Collections = new List<CollectionResult>
                {
                    new CollectionResult
                    {
                        TmdbId = "9",
                        Name = "Matrix",
                        Present = new List<PresentMovie> { new PresentMovie { Id = "1", Name = "The Matrix" } },
                        Missing = new List<MissingMovie>
                        {
                            new MissingMovie { TmdbId = "604", Name = "Reloaded", PremiereDate = old },
                            new MissingMovie { TmdbId = "605", Name = "Revolutions", PremiereDate = old }
                        }
                    }
                }
            };
            int Count(string query) => ResultFilter.FilterMovies(results, new HashSet<string>(), new ExportFilter { Query = query }).Sum(c => c.Missing.Count);
            Assert.Equal(2, Count(""));
            Assert.Equal(2, Count("the matrix"));
            Assert.Equal(1, Count("reloaded"));
            Assert.Equal(0, Count("alien"));
        }
    }
}
