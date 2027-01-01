using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Providers;
using GapFinder.Data;
using GapFinder.Scanning;
using NSubstitute;
using Xunit;

namespace GapFinder.Tests
{
    /// <summary>
    /// 2026-12-26: TMDB delivered cut-off answers (HTTP 200). Emby read the first parts of a collection only, and the
    /// other movies were listed as assigned to a wrong collection.
    /// </summary>
    public class IncompleteAnswerTests
    {
        private readonly ILibraryManager _libraries = Substitute.For<ILibraryManager>();
        private readonly IProviderManager _providers = Substitute.For<IProviderManager>();
        private readonly ProviderCache _cache = new ProviderCache(null);
        private readonly Movie _first = NewMovie(1, "Saw", "176");
        private readonly Movie _second = NewMovie(2, "Saw V", "11917");

        private static Movie NewMovie(long id, string name, string tmdb)
        {
            var movie = new Movie { Name = name, InternalId = id, ProductionYear = 2000 };
            movie.SetProviderId(MetadataProviders.Tmdb, tmdb);
            return movie;
        }

        private static RemoteSearchResult Part(string tmdb)
        {
            var part = new RemoteSearchResult { Name = "Part " + tmdb, ProductionYear = 2000, PremiereDate = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) };
            part.SetProviderId(MetadataProviders.Tmdb, tmdb);
            return part;
        }

        private void TmdbParts(params string[] ids) =>
            _providers.GetAllItems(Arg.Any<BoxSet>(), Arg.Any<LibraryOptions>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(ids.Select(Part).ToArray()));

        /// <summary>TMDB's own movie data, taken from the cache here.</summary>
        private void TmdbAssigns(Movie movie, params string[] collections) =>
            _cache.Movies[ProviderCache.MovieKey(movie.GetProviderId(MetadataProviders.Tmdb), null)] = new CachedMovieCollections
            {
                FetchedUtc = DateTime.UtcNow.AddMinutes(-1), Language = "-", Collections = collections.Select(c => new CollectionRef { TmdbId = c, Name = "Saw" }).ToList()
            };

        private void SavedParts(params string[] ids) => _cache.Collections["656"] = new CachedCollectionParts
        {
            FetchedUtc = DateTime.UtcNow.AddMinutes(-1), Language = "-", LocalMemberIds = new List<string> { "176", "11917" },
            Parts = ids.Select(i => new CachedPart { TmdbId = i, Name = i, PremiereDate = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) }).ToList()
        };

        private async Task<CollectionResult> Search()
        {
            var movies = new List<Movie> { _first, _second };
            _libraries.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(movies.ToArray<BaseItem>());
            _libraries.GetVirtualFolders().Returns(new List<VirtualFolderInfo>());
            // Emby/NFO name the collection for both movies.
            _libraries.GetLibraryOptions(Arg.Any<BaseItem>()).Returns(new LibraryOptions { ImportCollections = true });
            var imported = new LinkedItemInfo { Name = "Saw" };
            imported.ProviderIds = new ProviderIdDictionary { { "Tmdb", "656" } };
            _libraries.GetImportedCollections(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new[] { imported });
            var movieDb = Substitute.For<IRemoteMetadataProvider<Movie, MovieInfo>>();
            movieDb.Name.Returns("TheMovieDb");
            movieDb.GetMetadata(Arg.Any<MovieInfo>(), Arg.Any<CancellationToken>()).Returns<Task<MetadataResult<Movie>>>(_ => throw new NullReferenceException());
            _providers.GetEnabledMetadataProviders(Arg.Any<BaseItem>(), Arg.Any<LibraryOptions>()).Returns(new IMetadataProvider[] { movieDb });

            var scanner = new MovieCollectionScanner(_libraries, _providers, Substitute.For<IFileSystem>(), new GapFinderLogger(TestEnv.Logs()), _cache);
            scanner.CollectMovies(new List<LibraryInfo>());
            var candidates = await scanner.CollectCollectionsAsync(movies, 1, (n, e) => { }, CancellationToken.None);
            return (await scanner.ScanAsync(candidates, 1, (n, e) => { }, CancellationToken.None)).Collections.Single();
        }

        [Fact]
        public async Task Collection_without_a_movie_tmdb_assigns_to_it_is_incomplete()
        {
            TmdbAssigns(_first, "656");
            TmdbAssigns(_second, "656");
            TmdbParts("176", "215");

            var result = await Search();

            Assert.Contains("incomplete, it lacks: Saw V", result.Error);
            Assert.Empty(result.WronglyAssigned);
            Assert.Empty(result.Missing);
            Assert.Equal(2, result.Present.Count);
            Assert.False(_cache.Collections.ContainsKey("656"));
            // Asked again next time, in case TMDB really moved the movie.
            Assert.False(_cache.Movies.ContainsKey(ProviderCache.MovieKey("11917", null)));
            Assert.True(_cache.Movies.ContainsKey(ProviderCache.MovieKey("176", null)));
        }

        [Fact]
        public async Task Movie_only_emby_assigns_to_the_collection_is_still_wrong()
        {
            TmdbAssigns(_first, "656");
            TmdbAssigns(_second);
            TmdbParts("176", "215");

            var result = await Search();

            Assert.Null(result.Error);
            Assert.Equal("Saw V", Assert.Single(result.WronglyAssigned).Name);
            Assert.Single(result.Missing);
            Assert.True(_cache.Collections.ContainsKey("656"));
        }

        [Fact]
        public async Task Movie_that_could_not_be_looked_up_is_not_called_wrong_and_the_answer_is_not_saved()
        {
            TmdbAssigns(_first, "656");
            TmdbParts("176", "215");

            var result = await Search();

            Assert.Null(result.Error);
            Assert.Empty(result.WronglyAssigned);
            Assert.Equal(2, result.Present.Count);
            Assert.False(_cache.Collections.ContainsKey("656"));
        }

        [Fact]
        public async Task Incomplete_saved_answer_is_asked_again()
        {
            TmdbAssigns(_first, "656");
            TmdbAssigns(_second, "656");
            SavedParts("176");
            TmdbParts("176", "11917");

            var result = await Search();

            Assert.Null(result.Error);
            Assert.Equal(2, result.Present.Count);
            Assert.Equal(2, _cache.Collections["656"].Parts.Count);
        }

        [Fact]
        public async Task Complete_saved_answer_is_reused()
        {
            TmdbAssigns(_first, "656");
            TmdbAssigns(_second, "656");
            SavedParts("176", "11917");

            Assert.Null((await Search()).Error);
            await _providers.DidNotReceive().GetAllItems(Arg.Any<BoxSet>(), Arg.Any<LibraryOptions>(), Arg.Any<CancellationToken>());
        }
    }
}
