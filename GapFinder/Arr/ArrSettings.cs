using System;
using GapFinder.Api;
using GapFinder.Data;

namespace GapFinder.Arr
{
    /// <summary>
    /// The rules for saving the Sonarr/Radarr settings, shared by the Options tab, "Test connection" and Emby's own
    /// plugin configuration API: a saved API key is stored encrypted and only ever sent to the address it was saved with.
    /// </summary>
    internal static class ArrSettings
    {
        /// <summary>Settings received as a whole (Emby's plugin configuration API).</summary>
        public static void Apply(PluginConfiguration updated, PluginConfiguration saved) =>
            Apply(updated, saved,
                new ArrServiceDto
                {
                    Enabled = updated.SonarrEnabled,
                    Mode = updated.SonarrMode,
                    Url = updated.SonarrUrl,
                    ApiKey = updated.SonarrApiKey,
                    SearchNow = updated.SonarrSearchNow
                },
                new ArrServiceDto
                {
                    Enabled = updated.RadarrEnabled,
                    Mode = updated.RadarrMode,
                    Url = updated.RadarrUrl,
                    ApiKey = updated.RadarrApiKey,
                    SearchNow = updated.RadarrSearchNow,
                    QualityProfileId = updated.RadarrQualityProfileId,
                    QualityProfileName = updated.RadarrQualityProfileName,
                    RootFolder = updated.RadarrRootFolder,
                    MinimumAvailability = updated.RadarrMinimumAvailability
                });

        /// <summary>Checks both services and only then writes them to <paramref name="updated"/>.</summary>
        /// <param name="updated">The settings that will be saved.</param>
        /// <param name="saved">The current settings.</param>
        /// <exception cref="ArgumentException">Nothing must be saved; the message is shown to the user.</exception>
        public static void Apply(PluginConfiguration updated, PluginConfiguration saved, ArrServiceDto sonarrRequest, ArrServiceDto radarrRequest)
        {
            var sonarr = NormalizeService(sonarrRequest, "Sonarr");
            var radarr = NormalizeService(radarrRequest, "Radarr");
            var sonarrKey = KeyToSave("Sonarr", sonarrRequest, sonarr.Url, saved.SonarrUrl, saved.SonarrApiKey);
            var radarrKey = KeyToSave("Radarr", radarrRequest, radarr.Url, saved.RadarrUrl, saved.RadarrApiKey);
            ValidateApiMode("Sonarr", sonarr, sonarrKey);
            ValidateApiMode("Radarr", radarr, radarrKey);
            sonarrKey = Encrypt("Sonarr", sonarrKey);
            radarrKey = Encrypt("Radarr", radarrKey);

            updated.SonarrEnabled = sonarr.Enabled;
            updated.SonarrMode = sonarr.Mode;
            updated.SonarrUrl = sonarr.Url;
            updated.SonarrApiKey = sonarrKey;
            updated.SonarrSearchNow = sonarr.SearchNow;
            updated.RadarrEnabled = radarr.Enabled;
            updated.RadarrMode = radarr.Mode;
            updated.RadarrUrl = radarr.Url;
            updated.RadarrApiKey = radarrKey;
            updated.RadarrSearchNow = radarr.SearchNow;
            updated.RadarrQualityProfileId = radarr.QualityProfileId;
            updated.RadarrQualityProfileName = radarr.QualityProfileName;
            updated.RadarrRootFolder = radarr.RootFolder;
            updated.RadarrMinimumAvailability = radarr.MinimumAvailability;
        }

        public static string NormalizeMode(string mode) =>
            string.Equals(mode, "Api", StringComparison.OrdinalIgnoreCase) ? "Api" : "Link";

        public static string NormalizeAvailability(string value)
        {
            foreach (var v in new[] { "announced", "inCinemas", "released" })
            {
                if (string.Equals(value, v, StringComparison.OrdinalIgnoreCase))
                {
                    return v;
                }
            }
            return "released";
        }

        /// <summary>
        /// Validates the address: required when the service is enabled, http/https only, no trailing slash. No user
        /// info, query or fragment: the plugin appends "/api/v3/...", so a "?" or "#" would move the API path into the
        /// query/fragment, and credentials in the address would not be used but would show up in error messages.
        /// </summary>
        public static ArrServiceDto NormalizeService(ArrServiceDto service, string name)
        {
            var url = (service?.Url ?? string.Empty).Trim().TrimEnd('/');
            var enabled = service != null && service.Enabled;
            if (url.Length > 0)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new ArgumentException(name + ": please enter a full address starting with http:// or https://, e.g. http://nas:" + (name == "Sonarr" ? "8989" : "7878"));
                }
                if (uri.UserInfo.Length > 0 || url.IndexOf('?') >= 0 || url.IndexOf('#') >= 0)
                {
                    throw new ArgumentException(name + ": please enter only the address without user name, password, \"?\" or \"#\", e.g. http://nas:" + (name == "Sonarr" ? "8989" : "7878"));
                }
            }
            else if (enabled)
            {
                throw new ArgumentException(name + ": an address is required when the link is enabled.");
            }
            return new ArrServiceDto
            {
                Enabled = enabled,
                Mode = NormalizeMode(service?.Mode),
                Url = url,
                SearchNow = service != null && service.SearchNow,
                QualityProfileId = service?.QualityProfileId ?? 0,
                QualityProfileName = (service?.QualityProfileName ?? string.Empty).Trim(),
                RootFolder = (service?.RootFolder ?? string.Empty).Trim(),
                MinimumAvailability = NormalizeAvailability(service?.MinimumAvailability)
            };
        }

        /// <summary>
        /// The newly entered API key, or empty if the saved one is meant. Emby's API hands out the encrypted value, so
        /// it can come back: the saved value means "unchanged", any other encrypted value is never a key.
        /// </summary>
        public static string EnteredKey(string name, string apiKey, string savedKey)
        {
            var key = (apiKey ?? string.Empty).Trim();
            if (!SecretProtector.IsProtected(key))
            {
                return key;
            }
            if (!string.Equals(key, (savedKey ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException(name + ": the API key is an encrypted value, but not the saved one. Please enter the API key from " + name + " (Settings > General > API Key), or leave it empty to keep the saved key.");
            }
            return string.Empty;
        }

        /// <summary>Same address despite different spelling (case, default port, trailing slash).</summary>
        public static bool SameAddress(string a, string b)
        {
            if (!Uri.TryCreate((a ?? string.Empty).TrimEnd('/') + "/", UriKind.Absolute, out var x) ||
                !Uri.TryCreate((b ?? string.Empty).TrimEnd('/') + "/", UriKind.Absolute, out var y))
            {
                return false;
            }
            return Uri.Compare(x, y, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
        }

        /// <summary>
        /// The saved (encrypted) key, a newly entered one in plain text, or empty. Same rule as "Test connection": a
        /// saved key belongs to the saved address. Otherwise saving another address would send the encrypted key there
        /// in plain text with the next request. An empty address keeps the key, but afterwards every address is another one.
        /// </summary>
        private static string KeyToSave(string name, ArrServiceDto service, string newUrl, string savedUrl, string savedKey)
        {
            if (service != null && service.ClearApiKey)
            {
                return string.Empty;
            }
            var entered = EnteredKey(name, service?.ApiKey, savedKey);
            if (entered.Length > 0)
            {
                return entered;
            }
            // Plain text only got into the XML through Emby's API before 1.0.0.6 and was never usable.
            if (!SecretProtector.IsProtected(savedKey))
            {
                return string.Empty;
            }
            if (newUrl.Length > 0 && !SameAddress(newUrl, savedUrl))
            {
                throw new ArgumentException(name + ": the address differs from the saved one. Select \"API\" and enter the API key again, or tick \"Remove saved key\".");
            }
            return savedKey;
        }

        private static void ValidateApiMode(string name, ArrServiceDto service, string key)
        {
            if (!service.Enabled || service.Mode != "Api")
            {
                return;
            }
            if (key.Length == 0 || (SecretProtector.IsProtected(key) && SecretProtector.Unprotect(key) == null))
            {
                throw new ArgumentException(name + ": an API key is required for the API connection (" + name + " > Settings > General > API Key).");
            }
            if (name == "Radarr" && (service.QualityProfileId <= 0 || string.IsNullOrEmpty(service.RootFolder)))
            {
                throw new ArgumentException("Radarr: please click \"Test connection\" and choose a quality profile and a root folder.");
            }
        }

        /// <summary>Encrypts a newly entered key and checks that it can be read again; a saved one stays as it is.</summary>
        private static string Encrypt(string name, string key)
        {
            if (key.Length == 0 || SecretProtector.IsProtected(key))
            {
                return key;
            }
            var value = SecretProtector.Protect(key);
            if (SecretProtector.Unprotect(value) != key)
            {
                throw new ArgumentException(name + ": the API key could not be stored encrypted (secret.key in the plugin data folder is not readable).");
            }
            return value;
        }
    }
}
