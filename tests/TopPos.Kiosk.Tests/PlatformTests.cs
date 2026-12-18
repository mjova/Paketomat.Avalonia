using System.Runtime.Versioning;
using TopPos.Platform;
using TopPos.Platform.Linux;
using TopPos.Platform.Windows;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>v4: platformski sloj (putanje, jedna instanca, zvuk).</summary>
	public class PlatformTests : IDisposable
	{
		private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("toppos-platform-");

		public void Dispose() => _dir.Delete(recursive: true);

		/// <summary>Kanal ka Agentu bez Enabled u config-u: Linux uključen (Agent radi samo preko kanala), Windows isključen kao v2.</summary>
		[Fact]
		public void Agent_channel_is_enabled_by_default_only_on_linux()
			=> Assert.Equal(OperatingSystem.IsLinux(), PlatformServices.AgentChannelEnabledByDefault);

		[Fact]
		public void Linux_paths_without_systemd_are_next_to_the_program()
		{
			var paths = new LinuxAppPaths(_ => null);

			Assert.Equal(AppContext.BaseDirectory, paths.ProgramDirectory);
			Assert.Equal(AppContext.BaseDirectory, paths.ConfigurationDirectory);
			Assert.Equal(AppContext.BaseDirectory, paths.StateDirectory);
			Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Logs"), paths.LogDirectory);
		}

		[Fact]
		public void Linux_paths_under_systemd_use_its_directories_first_one_wins()
		{
			var environment = new Dictionary<string, string> {
				["CONFIGURATION_DIRECTORY"] = "/etc/paketomat",
				["STATE_DIRECTORY"] = "/var/lib/paketomat:/var/lib/other",
				["LOGS_DIRECTORY"] = "/var/log/paketomat",
			};
			var paths = new LinuxAppPaths(name => environment.GetValueOrDefault(name));

			Assert.Equal(AppContext.BaseDirectory, paths.ProgramDirectory);
			Assert.Equal("/etc/paketomat", paths.ConfigurationDirectory);
			Assert.Equal("/var/lib/paketomat", paths.StateDirectory);
			Assert.Equal("/var/log/paketomat", paths.LogDirectory);
		}

		[Fact]
		public void Windows_paths_keep_v2_layout()
		{
			var paths = new WindowsAppPaths();

			Assert.Equal(AppContext.BaseDirectory, paths.ConfigurationDirectory);
			Assert.Equal(AppContext.BaseDirectory, paths.StateDirectory);     // Agent čita status.lock uz program
			Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Logs"), paths.LogDirectory);
		}

		/// <summary>Zaključan fajl: druga instanca ne dobija mesto dok ga prva drži (radi i na Windows-u, FileShare.None).</summary>
		/// <summary>v4: izjava kanala nudi ono što transport te platforme otvara — pipe na Windows-u, socket na Linuxu.</summary>
		[Fact]
		public void Channel_address_in_declaration_matches_the_platform_transport()
		{
			var address = PlatformServices.SelectAgentChannelAddress("TopPos.Kiosk.Agent.v1", "/run/toppos-kiosk/agent.v1.sock");

			if (OperatingSystem.IsWindows()) {
				Assert.Equal(new AgentChannelAddress("TopPos.Kiosk.Agent.v1", null), address);
			}
			else {
				Assert.Equal(new AgentChannelAddress(null, "/run/toppos-kiosk/agent.v1.sock"), address);
			}
			// Boot identitet (ugovor tačka 5) postoji samo uz socket, tj. na Linuxu.
			Assert.Equal(OperatingSystem.IsWindows(), PlatformServices.ProcessInfo.GetCurrentProcessBootIdentity() == null);
		}

		[Fact]
		public void Lock_file_guard_allows_one_instance_at_a_time()
		{
			var guard = new LinuxSingleInstanceGuard(Path.Combine(_dir.FullName, LinuxSingleInstanceGuard.LockFileName));

			using (var first = guard.TryAcquire()) {
				Assert.NotNull(first);
				Assert.Null(guard.TryAcquire());
			}
			using var again = guard.TryAcquire();
			Assert.NotNull(again);
		}

		/// <summary>
		/// Fajl koji je ostavio drugi korisnik nema pravo upisa za ovog: otvara se samo za čitanje i zaključava. Nov fajl dobija
		/// prava za sve (umask ih skida).
		/// </summary>
		[LinuxFact]
		[SupportedOSPlatform("linux")]
		public void Lock_file_without_write_permission_is_still_locked_and_new_file_is_shared()
		{
			var path = Path.Combine(_dir.FullName, LinuxSingleInstanceGuard.LockFileName);
			var guard = new LinuxSingleInstanceGuard(path);

			using (var created = guard.TryAcquire()) {
				Assert.NotNull(created);
			}
			Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
						 | UnixFileMode.OtherRead | UnixFileMode.OtherWrite, File.GetUnixFileMode(path));

			File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
			using var first = guard.TryAcquire();
			Assert.NotNull(first);
			Assert.Null(guard.TryAcquire());
		}

		/// <summary>Bez prava na folder lock fajla: greška sa putanjom, ne „druga instanca radi“.</summary>
		[LinuxFact]
		[SupportedOSPlatform("linux")]
		public void Lock_file_without_access_is_an_error_not_a_running_instance()
		{
			var locked = Directory.CreateDirectory(Path.Combine(_dir.FullName, "locked"));
			File.SetUnixFileMode(locked.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
			try {
				if (Environment.UserName == "root") {
					return;     // root ima pristup svemu
				}
				var guard = new LinuxSingleInstanceGuard(Path.Combine(locked.FullName, LinuxSingleInstanceGuard.LockFileName));
				var ex = Assert.Throws<InvalidOperationException>(guard.TryAcquire);
				Assert.Contains(locked.FullName, ex.Message);
			}
			finally {
				File.SetUnixFileMode(locked.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
			}
		}

		[WindowsFact("imenovani mutex")]
		[SupportedOSPlatform("windows")]
		public void Mutex_guard_allows_one_instance_at_a_time()
		{
			var guard = new WindowsSingleInstanceGuard($"TopPos.Kiosk.Tests.{Guid.NewGuid():N}");

			var first = guard.TryAcquire();
			Assert.NotNull(first);
			var second = Task.Run(guard.TryAcquire).Result;     // druga nit, kao drugi proces u istoj sesiji
			Assert.Null(second);
			first.Dispose();
		}

		/// <summary>
		/// SIGTERM (systemd stop) i SIGHUP (prekid terminala ili sesije) stižu kao zahtev za gašenje, a proces ne prekida
		/// runtime — uredan izlazak radi kiosk. Bez obrade SIGHUP-a proces odmah umire (VM 10.11.2026: logind scope šalje
		/// SIGTERM i SIGHUP zajedno, kiosk nije stigao do završnog upisa).
		/// </summary>
		[LinuxTheory]
		[InlineData("TERM", System.Runtime.InteropServices.PosixSignal.SIGTERM)]
		[InlineData("HUP", System.Runtime.InteropServices.PosixSignal.SIGHUP)]
		public void Shutdown_signal_is_reported_and_does_not_end_the_process(string name, System.Runtime.InteropServices.PosixSignal expected)
		{
			using var received = new ManualResetEventSlim();
			System.Runtime.InteropServices.PosixSignal? signal = null;
			using (new ShutdownSignal(s => { signal = s; received.Set(); })) {
				using var kill = System.Diagnostics.Process.Start("kill", $"-{name} {Environment.ProcessId}");
				kill.WaitForExit();
				Assert.True(received.Wait(TimeSpan.FromSeconds(10)), $"SIG{name} nije stigao");
			}
			Assert.Equal(expected, signal);
		}

		[Fact]
		public void Single_instance_mutex_name_is_the_one_v2_uses()
			=> Assert.Equal("TopPos.Client.WPF.SingleInstance", WindowsSingleInstanceGuard.V2MutexName);

		/// <summary>
		/// Pušta stvaran zvuk, pa radi samo uz <c>TOPPOS_AUDIO_TEST_FILE</c> (putanja do mp3): na Windows-u LibVLC dolazi iz paketa,
		/// na Linuxu mora biti instaliran (<c>libvlc5</c>, <c>vlc-plugin-base</c>).
		/// </summary>
		[Fact]
		public void Audio_player_plays_queued_files_in_order_and_becomes_idle()
		{
			var file = Environment.GetEnvironmentVariable("TOPPOS_AUDIO_TEST_FILE");
			if (string.IsNullOrEmpty(file)) {
				return;
			}
			var log = new KioskOperationCoordinatorTests.ListLogger();
			// Kroz PlatformServices, kao kiosk (na Linuxu i resolver za libvlc.so.5).
			using var player = Assert.IsType<VlcAudioPlayer>(PlatformServices.CreateAudioPlayer(Path.GetDirectoryName(file)!, log));

			player.Play(Path.GetFileName(file));
			player.Play(Path.GetFileName(file));
			Assert.False(player.IsIdle);

			Assert.True(SpinWait.SpinUntil(() => player.IsIdle, TimeSpan.FromSeconds(30)), "zvuk se nije završio");
			Assert.DoesNotContain(log.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
		}

		[Fact]
		public void Audio_player_reset_empties_the_queue()
		{
			var file = Environment.GetEnvironmentVariable("TOPPOS_AUDIO_TEST_FILE");
			if (string.IsNullOrEmpty(file)) {
				return;
			}
			using var player = Assert.IsType<VlcAudioPlayer>(PlatformServices.CreateAudioPlayer(Path.GetDirectoryName(file)!, logger: null));

			player.Play(Path.GetFileName(file));
			player.Play(Path.GetFileName(file));
			player.Reset();

			Assert.True(player.IsIdle);
		}
	}
}