using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using GapFinder.Api;
using GapFinder.Arr;
using GapFinder.Data;
using GapFinder.Scanning;
using NSubstitute;
using Xunit;

namespace GapFinder.Tests
{
    /// <summary>
    /// Saving the settings: Emby's own API (Plugin.UpdateConfiguration) follows the same address/key rules as the
    /// Options tab, settings are replaced as a whole, and the Options tab and the search start do not overwrite each other.
    /// </summary>
    public class SettingsRuleTests : IDisposable
    {
        private const string SonarrKey = "TESTKEY-sonarr-saved-0001";
        private const string RadarrKey = "TESTKEY-radarr-saved-0001";
        private const string NewKey = "TESTKEY-entered-0002";
        private readonly TestEnv _env = new TestEnv();
        private readonly string _sonarrValue;
        private readonly string _radarrValue;

        public SettingsRuleTests()
        {
            _env.Plugin.UpdateConfiguration(new PluginConfiguration
            {
                SonarrUrl = "http://nas:8989",
                SonarrApiKey = SonarrKey,
                RadarrUrl = "http://nas:7878",
                RadarrApiKey = RadarrKey,
                CsvDelimiter = "Tab",
                MaxParallelRequests = 3
            });
            _sonarrValue = Current.SonarrApiKey;
            _radarrValue = Current.RadarrApiKey;
        }

        public void Dispose() => _env.Dispose();

        private PluginConfiguration Current => _env.Plugin.Configuration;

        private static GapFinderService Service() => new GapFinderService(
            Substitute.For<ILibraryManager>(), Substitute.For<IProviderManager>(), Substitute.For<IFileSystem>(),
            Substitute.For<ICollectionManager>(), Substitute.For<ILibraryMonitor>(), TestJson.Create(), TestEnv.Logs());

        /// <summary>What a client gets from Emby and sends back: a separate object with the encrypted keys.</summary>
        private PluginConfiguration Received(Action<PluginConfiguration> change)
        {
            var received = _env.SavedConfiguration();
            change(received);
            return received;
        }

        private static void Set(PluginConfiguration config, string service, string url, string key)
        {
            if (url != null) { typeof(PluginConfiguration).GetProperty(service + "Url").SetValue(config, url); }
            if (key != null) { typeof(PluginConfiguration).GetProperty(service + "ApiKey").SetValue(config, key); }
        }

        private static string KeyOf(PluginConfiguration config, string service) =>
            (string)typeof(PluginConfiguration).GetProperty(service + "ApiKey").GetValue(config);

        private ArgumentException Rejected(Action save)
        {
            var before = Current;
            var xml = _env.SavedXml;
            var ex = Assert.Throws<ArgumentException>(save);
            Assert.Same(before, Current);
            Assert.Equal(xml, _env.SavedXml);
            foreach (var secret in new[] { SonarrKey, RadarrKey, NewKey, _sonarrValue, _radarrValue, SecretProtector.Prefix })
            {
                Assert.DoesNotContain(secret, ex.ToString());
            }
            return ex;
        }

        // --- Emby's own API ---

        [Theory]
        [InlineData("Sonarr", true)]
        [InlineData("Sonarr", false)]
        [InlineData("Radarr", true)]
        [InlineData("Radarr", false)]
        public void New_address_without_a_new_key_is_rejected(string service, bool sendSavedValue)
        {
            var key = sendSavedValue ? KeyOf(Current, service) : string.Empty;
            var ex = Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => Set(c, service, "http://other:1", key))));
            Assert.StartsWith(service, ex.Message);
        }

        [Theory]
        [InlineData("Sonarr", "")]
        [InlineData("Sonarr", "  ")]
        [InlineData("Radarr", "")]
        [InlineData("Radarr", null)]
        public void Same_address_keeps_the_saved_key(string service, string key)
        {
            var saved = KeyOf(Current, service);
            _env.Plugin.UpdateConfiguration(Received(c =>
            {
                typeof(PluginConfiguration).GetProperty(service + "ApiKey").SetValue(c, key);
                c.LogLevel = "Errors";
            }));
            Assert.Equal(saved, KeyOf(Current, service));
            Assert.Equal(saved, KeyOf(_env.SavedConfiguration(), service));
            Assert.Equal("Errors", _env.SavedConfiguration().LogLevel);

            _env.Plugin.UpdateConfiguration(Received(c => { }));
            Assert.Equal(saved, KeyOf(Current, service));
        }

        [Theory]
        [InlineData("Sonarr")]
        [InlineData("Radarr")]
        public void Plain_key_is_stored_encrypted(string service)
        {
            _env.Plugin.UpdateConfiguration(Received(c => Set(c, service, "http://other:1/", " " + NewKey + " ")));
            Assert.DoesNotContain(NewKey, _env.SavedXml);
            Assert.Equal(NewKey, SecretProtector.Unprotect(KeyOf(_env.SavedConfiguration(), service)));
            Assert.Equal("http://other:1", typeof(PluginConfiguration).GetProperty(service + "Url").GetValue(Current));
        }

        [Fact]
        public void Another_encrypted_value_is_rejected()
        {
            var other = SecretProtector.Protect(NewKey);
            var values = new[]
            {
                other, " " + other, other.ToUpperInvariant(), _radarrValue, _sonarrValue.ToUpperInvariant(),
                _sonarrValue.Substring(0, _sonarrValue.Length - 4), "emby-encrypted:v2:AAAA", "emby-encrypted:"
            };
            foreach (var value in values)
            {
                Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => c.SonarrApiKey = value)));
                Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => Set(c, "Sonarr", "http://other:1", value))));
            }
        }

        [Theory]
        [InlineData("file:///etc/passwd")]
        [InlineData("nas:8989")]
        [InlineData("http://user:secret@nas:8989")]
        [InlineData("http://nas:8989/?x=1")]
        [InlineData("http://nas:8989/#x")]
        public void Invalid_address_is_rejected(string url)
        {
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => Set(c, "Sonarr", url, NewKey))));
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => Set(c, "Radarr", url, NewKey))));
        }

        [Theory]
        [InlineData("Sonarr")]
        [InlineData("Radarr")]
        public void Emptying_the_address_first_does_not_help(string service)
        {
            var saved = KeyOf(Current, service);
            _env.Plugin.UpdateConfiguration(Received(c => Set(c, service, string.Empty, string.Empty)));
            Assert.Equal(saved, KeyOf(Current, service));

            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => Set(c, service, "http://other:1", string.Empty))));
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => Set(c, service, "http://other:1", saved))));
            var dto = new ArrServiceDto { Url = "http://other:1" };
            Rejected(() => Service().Post(new SaveOptions { Sonarr = service == "Sonarr" ? dto : null, Radarr = service == "Radarr" ? dto : null }));
        }

        [Fact]
        public void Nothing_is_saved_when_only_one_service_is_rejected()
        {
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c =>
            {
                Set(c, "Sonarr", "http://new:1", NewKey);
                Set(c, "Radarr", "http://other:1", string.Empty);
                c.LogLevel = "Nothing";
            })));
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c =>
            {
                Set(c, "Sonarr", "http://other:1", string.Empty);
                Set(c, "Radarr", "http://new:1", NewKey);
            })));
            Rejected(() => Service().Post(new SaveOptions
            {
                LogLevel = "Nothing",
                Sonarr = new ArrServiceDto { Url = "http://new:1", ApiKey = NewKey },
                Radarr = new ArrServiceDto { Url = "http://other:1" }
            }));
        }

        [Fact]
        public void Api_connection_needs_a_key_profile_and_folder_on_both_ways()
        {
            _env.Plugin.UpdateConfiguration(Received(c => { c.SonarrEnabled = true; c.SonarrMode = "api"; }));
            Assert.Equal("Api", Current.SonarrMode);
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => { c.RadarrEnabled = true; c.RadarrMode = "Api"; })));
            Rejected(() => _env.Plugin.UpdateConfiguration(Received(c => { c.SonarrUrl = string.Empty; })));
        }

        [Fact]
        public void Nothing_is_saved_once_the_uninstall_started()
        {
            var received = Received(c => c.LogLevel = "Errors");
            _env.Plugin.OnUninstalling();
            Assert.Null(_env.SavedXml);

            Assert.Throws<ArgumentException>(() => _env.Plugin.UpdateConfiguration(received));
            Assert.Throws<ArgumentException>(() => Service().Post(new SaveOptions()));
            Assert.Throws<ArgumentException>(() => Service().Post(new StartScan { ScanSeries = true }));
            _env.Plugin.SaveConfiguration();

            Assert.Null(_env.SavedXml);
            Assert.False(Directory.Exists(_env.Plugin.DataFolder));
        }

        [Fact]
        public async Task Uninstall_waits_for_a_running_save_and_deletes_it()
        {
            using (var saving = new ManualResetEventSlim())
            using (var go = new ManualResetEventSlim())
            {
                _env.BeforeSave = () => { saving.Set(); go.Wait(TimeSpan.FromSeconds(10)); };
                var received = Received(c => c.LogLevel = "Errors");
                var save = Task.Run(() => _env.Plugin.UpdateConfiguration(received));
                Assert.True(saving.Wait(TimeSpan.FromSeconds(10)));
                var uninstall = Task.Run(() => _env.Plugin.OnUninstalling());
                Assert.NotSame(uninstall, await Task.WhenAny(uninstall, Task.Delay(300)));
                go.Set();
                await save;
                await uninstall;
            }
            Assert.Null(_env.SavedXml);
        }

        // --- Options tab and "Test connection" ---

        [Fact]
        public void Own_page_changes_removes_and_keeps_keys_as_before()
        {
            var service = Service();
            SaveOptions Request(string url, string key, bool clear = false) => new SaveOptions
            {
                LogLevel = "All",
                Sonarr = new ArrServiceDto { Url = url, ApiKey = key, ClearApiKey = clear },
                Radarr = new ArrServiceDto { Url = "http://nas:7878" }
            };

            service.Post(Request("http://nas:8989", string.Empty));
            Assert.Equal(_sonarrValue, Current.SonarrApiKey);
            service.Post(Request("http://nas:8989", _sonarrValue));
            Assert.Equal(_sonarrValue, Current.SonarrApiKey);

            service.Post(Request("http://other:1", NewKey));
            Assert.Equal(NewKey, SecretProtector.Unprotect(Current.SonarrApiKey));
            Assert.DoesNotContain(NewKey, _env.SavedXml);
            Rejected(() => service.Post(Request("http://other:1", _sonarrValue)));

            service.Post(Request("http://third:1", string.Empty, clear: true));
            Assert.Equal(string.Empty, _env.SavedConfiguration().SonarrApiKey);
            Assert.Equal("http://third:1", Current.SonarrUrl);
            Assert.Equal(_radarrValue, Current.RadarrApiKey);
        }

        [Fact]
        public void Test_connection_never_sends_an_encrypted_value_as_key()
        {
            using (var saved = new MockHttp(ctx => MockHttp.Json(ctx, "{\"appName\":\"Sonarr\",\"version\":\"9\"}")))
            using (var foreign = new MockHttp(ctx => MockHttp.Json(ctx, "{\"appName\":\"Sonarr\",\"version\":\"9\"}")))
            {
                _env.Plugin.UpdateConfiguration(Received(c => Set(c, "Sonarr", saved.Url, SonarrKey)));
                var value = Current.SonarrApiKey;
                TestArrConnection Request(string url, string key) => new TestArrConnection { Service = "Sonarr", Url = url, ApiKey = key };

                Assert.True(((ArrTestResult)Service().Post(Request(saved.Url, value))).Ok);
                Assert.Equal(new[] { SonarrKey }, saved.Requests.Select(r => r.ApiKey).ToArray());

                Assert.False(((ArrTestResult)Service().Post(Request(foreign.Url, value))).Ok);
                Assert.Throws<ArgumentException>(() => Service().Post(Request(foreign.Url, _radarrValue)));
                Assert.Empty(foreign.Requests);
            }
        }

        // --- Replacing the settings ---

        /// <summary>Gives every setting a value that is not the default.</summary>
        private void FillAll()
        {
            _env.Plugin.UpdateConfiguration(Received(c =>
            {
                foreach (var p in typeof(PluginConfiguration).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(p => p.CanWrite && !p.Name.EndsWith("Url") && !p.Name.EndsWith("ApiKey")))
                {
                    var value = p.GetValue(c);
                    p.SetValue(c, p.PropertyType == typeof(bool) ? !(bool)value
                        : p.PropertyType == typeof(int) ? (int)value + 1
                        : p.PropertyType == typeof(string[]) ? new[] { "lib" }
                        : p.Name.EndsWith("Mode") ? "Api"
                        : p.Name == "LogLevel" ? "Errors"
                        : p.Name == "RadarrMinimumAvailability" ? "announced"
                        : (object)("x-" + p.Name));
                }
            }));
        }

        private static string[] Changed(PluginConfiguration a, PluginConfiguration b) =>
            typeof(PluginConfiguration).GetProperties().Where(p =>
                p.PropertyType == typeof(string[]) ? !((string[])p.GetValue(a)).SequenceEqual((string[])p.GetValue(b)) : !Equals(p.GetValue(a), p.GetValue(b)))
            .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        [Fact]
        public void Every_setting_survives_saving_the_options_and_starting_a_search()
        {
            FillAll();
            var before = _env.SavedConfiguration();
            var options = (OptionsDto)Service().Get(new GetOptions());
            Service().Post(new SaveOptions { LogLevel = "Nothing", Sonarr = options.Sonarr, Radarr = options.Radarr });
            Assert.Equal(new[] { "LogLevel" }, Changed(before, _env.SavedConfiguration()));
            Assert.Empty(Changed(Current, _env.SavedConfiguration()));

            before = _env.SavedConfiguration();
            StartScan(new StartScan { ScanSeries = !before.ScanSeries, ScanMovies = true, LibraryIds = new[] { "other" }, MaxParallelRequests = 5 });
            Assert.Subset(new[] { "ScanSeries", "ScanMovies", "LibraryIds", "MaxParallelRequests" }.ToHashSet(), Changed(before, _env.SavedConfiguration()).ToHashSet());
            Assert.Equal(new[] { "other" }, _env.SavedConfiguration().LibraryIds);
            Assert.Equal(5, _env.SavedConfiguration().MaxParallelRequests);
        }

        private static void StartScan(StartScan request)
        {
            Service().Post(request);
            Assert.True(SpinWait.SpinUntil(() => !ScanManager.GetStatus().IsRunning, TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task Search_start_and_saving_the_options_do_not_overwrite_each_other()
        {
            using (var saving = new ManualResetEventSlim())
            using (var go = new ManualResetEventSlim())
            {
                _env.BeforeSave = () => { saving.Set(); go.Wait(TimeSpan.FromSeconds(10)); };
                var options = Task.Run(() => Service().Post(new SaveOptions
                {
                    LogLevel = "Errors",
                    Sonarr = new ArrServiceDto { Url = "http://other:1", ApiKey = NewKey },
                    Radarr = new ArrServiceDto { Url = "http://nas:7878" }
                }));
                Assert.True(saving.Wait(TimeSpan.FromSeconds(10)));
                var search = Task.Run(() => StartScan(new StartScan { ScanMovies = true, LibraryIds = new[] { "lib" }, MaxParallelRequests = 5 }));
                Assert.NotSame(search, await Task.WhenAny(search, Task.Delay(300)));
                go.Set();
                await options;
                await search;
            }
            foreach (var config in new[] { Current, _env.SavedConfiguration() })
            {
                Assert.Equal("Errors", config.LogLevel);
                Assert.Equal("http://other:1", config.SonarrUrl);
                Assert.Equal(NewKey, SecretProtector.Unprotect(config.SonarrApiKey));
                Assert.Equal(new[] { "lib" }, config.LibraryIds);
                Assert.Equal(5, config.MaxParallelRequests);
                Assert.Equal("Tab", config.CsvDelimiter);
            }
        }

        [Fact]
        public void Settings_in_use_are_never_changed_in_place()
        {
            var inUse = Current;
            Service().Post(new SaveOptions { Sonarr = new ArrServiceDto { Url = "http://other:1", ApiKey = NewKey }, Radarr = new ArrServiceDto() });
            Assert.NotSame(inUse, Current);
            Assert.Equal("http://nas:8989", inUse.SonarrUrl);
            Assert.Equal(_sonarrValue, inUse.SonarrApiKey);
        }

        [Fact]
        public void Failed_write_keeps_the_old_settings_and_is_reported()
        {
            var saves = new Action[]
            {
                () => Service().Post(new SaveOptions { LogLevel = "Errors", Sonarr = new ArrServiceDto { Url = "http://other:1", ApiKey = NewKey }, Radarr = new ArrServiceDto() }),
                () => Service().Post(new StartScan { ScanMovies = true, LibraryIds = new[] { "lib" }, MaxParallelRequests = 5 }),
                () => _env.Plugin.UpdateConfiguration(Received(c => c.LogLevel = "Errors"))
            };
            foreach (var save in saves)
            {
                // Only the first write fails, e.g. because the drive is full: the file is already empty by then.
                var failures = 1;
                _env.BeforeSave = () => { if (failures-- > 0) { throw new IOException("Disk full"); } };
                var ex = Rejected(save);
                Assert.Contains("not saved", ex.Message);
                Assert.Contains("Disk full", ex.Message);
                Assert.False(ScanManager.GetStatus().IsRunning);

                // Every write fails.
                var before = Current;
                _env.BeforeSave = () => throw new IOException("Disk full");
                Assert.Throws<ArgumentException>(save);
                Assert.Same(before, Current);
                _env.BeforeSave = () => { };
                _env.Plugin.SaveConfiguration();
            }
        }
    }

    /// <summary>Permissions of secret.key (Linux/macOS only, see SecretProtector.RestrictToOwner).</summary>
    public class KeyFilePermissionTests : IDisposable
    {
        private readonly TestEnv _env = new TestEnv();
        private string KeyFile => Path.Combine(_env.Plugin.DataFolder, "secret.key");

        public void Dispose() => _env.Dispose();

        private sealed class UnixFactAttribute : FactAttribute
        {
            public UnixFactAttribute()
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) { Skip = "Needs Linux or macOS."; }
            }
        }

        private static void RestrictExistingKey() =>
            typeof(SecretProtector).GetMethod("RestrictExistingKey", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);

        [Fact]
        public void Start_keeps_the_content_of_an_existing_key_and_creates_none()
        {
            RestrictExistingKey();
            Assert.False(Directory.Exists(_env.Plugin.DataFolder));

            var value = SecretProtector.Protect("abc");
            var content = File.ReadAllBytes(KeyFile);
            Assert.Equal(64, content.Length);
            RestrictExistingKey();
            Assert.Equal(content, File.ReadAllBytes(KeyFile));
            Assert.Equal("abc", SecretProtector.Unprotect(value));
        }

#pragma warning disable CA1416 // Skipped on Windows.
        [UnixFact]
        public void New_key_file_is_readable_only_by_its_owner()
        {
            SecretProtector.Protect("abc");
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyFile));
        }

        [UnixFact]
        public void Existing_key_file_is_restricted_at_start()
        {
            SecretProtector.Protect("abc");
            File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            RestrictExistingKey();
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyFile));
        }
#pragma warning restore CA1416
    }
}
