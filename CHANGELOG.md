# Changelog

## 1.0.0.6

- Series that Emby still lists as "Ended" although new episodes are announced: when an episode has a future date,
  episodes without a date no longer count as missing but as upcoming, and the episode list is fetched at every search.
- Incomplete answers of TMDB are recognized: when a collection lacks a movie that TMDB itself assigns to it, the
  collection is listed under "could not be loaded" instead of listing its movies as assigned to a wrong collection.
  Such answers are not saved, and those saved by older versions are asked again.
- Security: Emby's own API for plugin settings (`POST /Plugins/{Id}/Configuration`, administrators only) now follows
  the same rules as the Options tab. Before, a new Sonarr/Radarr address could be saved there without entering the API
  key again, and the saved key was then sent to the new address. A key in plain text is now encrypted there too.
- Security: on Linux, `secret.key` is readable only by the account Emby runs as, if the drive supports permissions.
  This also applies to an existing file after the update; saved API keys stay valid.
- Settings are replaced as a whole when saved, so a running request never works with half-changed settings. If the file
  cannot be written, the old settings stay in effect and the page shows the error.

## 1.0.0.5

- The "Check your library settings" hint was hidden when nothing missing was found - exactly when it matters.
- "Both" with only movie (or only series) libraries selected no longer replaces the saved results of the other tab
  with an empty list.
- A search could stay "running" until the server was restarted when the libraries could not be read.
- An unreadable ignore list is no longer overwritten; a damaged file is kept as a copy.
- Sonarr/Radarr: saving another address asks for the API key again, so the saved key is never sent to a new address.
- Sonarr: seasons released on one day with a different numbering are matched by title instead of by number.
- The export uses all filters of the page, including text, status, "Only completely missing seasons" and "+N upcoming".
- NFO files that are not saved as UTF-8 are reported and left unchanged instead of losing their umlauts.
- "Remove from collection"/"Remove collection": a movie whose NFO could not be changed stays in the list. Both are
  blocked while a search is running, which would otherwise list the removed entries again.
- Movies with only an IMDb id are no longer listed as assigned to a wrong collection, and no longer as missing when
  title and year match.
- Answers of TheTVDB/TMDB are kept when a search fails, not only when it is cancelled.
- Results, ignore list and cache are replaced in one step where the file system supports it, so a crash does not
  lose them.
- Sonarr/Radarr: a connection that breaks off is reported as an error for that movie instead of failing the whole
  action; after an error "Send to Radarr" can be clicked again.
- The page could show a finished search as running when an old status answer arrived late.

## 1.0.0.4

- Air and release dates were shown one day too early on servers east of UTC (e.g. Europe), and episodes counted as
  aired one day too early. Emby stores these dates as midnight in the server's time zone; Gap Finder now uses that
  calendar day everywhere (page, CSV export, Sonarr matching). Saved results are corrected without a new search.
- Far fewer requests to TheTVDB/TMDB. Emby's library scan does not ask the providers for existing items, but every
  Gap Finder search asked again for every series, movie and collection. Answers that rarely change are now kept in
  `provider-cache.json` and reused: episode lists of ended series (60-74 days, or until the series continues), the
  collection of each movie (30-44 days - TMDB's movie request includes cast, images and trailers, of which only the
  collection is needed) and the movies of each collection (14-28 days, 3 days while a movie is announced or
  undated, at once when a new movie of the collection is added). The checkbox "Ask TheTVDB/TMDB for everything
  again" ignores the saved answers for one search. The log shows how many requests were sent and reused.

## 1.0.0.3

- Confirmations and messages (e.g. "Clear search", "Remove collection", Sonarr/Radarr) use Emby's own dialogs instead
  of the browser's, which some browsers and embedded views block.
- Series cards: year and status next to the title, the episode count on its own line. "Library: <name>" is shown
  only when the listed series come from more than one library.
- Cards: numbers on top, actions below. The order is the same everywhere: metadata provider, Sonarr/Radarr, Ignore.
- Movie collections: a movie's collection is now taken from Emby's imported collection information and from
  TheMovieDb together. Before, libraries with "Import collection information" used only Emby's entry, so movies
  whose metadata had not been refreshed yet were not found in their collection. Searches in such libraries can take
  a little longer.

## 1.0.0.2

- Series: a "+N upcoming" button per series shows its upcoming episodes and episodes without an air date (only when
  it has any). They stay hidden until clicked; the numbers in the card still count aired episodes only.
- The date column now shows "upcoming <date>" (movies: "unreleased <date>") and "no date" in orange instead of a
  label after the title.
- The tagline "Find the missing pieces of your media library." is shown under the page title.
- The expand arrows of the cards use Emby's own icons.

## 1.0.0.1

- Missing episodes without an air date (common for old series on TheTVDB) are now shown as aired when the series
  has ended or a later episode has already aired. Before, they were only visible with "Upcoming / no air date" -
  the same gap as in Emby's own missing episodes list. Takes effect after a new search.

## 1.0.0.0

First release.

- Search for missing episodes/seasons of series and missing movies of movie collections
- Ignore list, filters, sorting, CSV/JSON export
- Hints for outdated collection information (collections removed from TMDB, wrong assignments) with
  ignore/remove actions
- Optional Sonarr/Radarr integration (link or API)
- Hint when a library has no suitable metadata downloader
- Supports Emby Server 4.10 and newer
