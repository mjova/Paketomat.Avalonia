using Flatsoft.Common;
using TopPos.Kiosk.ViewModels;
using TopPos.Service;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>
	/// Čuvar ekrana: podešavanja (<see cref="ScreenSaverConfiguration"/>) i kad se pali i gasi (<see cref="ScreenSaverViewModel"/>).
	/// Prvi dodir i rad u glavnom prozoru proveravaju testovi prikaza (TopPos.Kiosk.UI.Tests).
	/// </summary>
	public class ScreenSaverTests
	{
		private static readonly TimeSpan __idle = TimeSpan.FromSeconds(ScreenSaverConfiguration.DefaultIdleTimeInSeconds);
		private static readonly TimeSpan __move = TimeSpan.FromSeconds(ScreenSaverConfiguration.DefaultMoveIntervalInSeconds);

		[Fact]
		public void Missing_section_gets_defaults_and_is_reported()
		{
			var config = new AppConfiguration {
				General = new GeneralConfiguration(),
				Locker = new LockerConfiguration(),
				TopPosService = new TopPosServiceConfiguration(),
				PosTerminal = new PosTerminalConfiguration(),
				BarcodeScanner = new BarcodeScannerConfiguration()
			};

			var defaulted = config.NormalizeAndValidate();

			Assert.Contains("ScreenSaver", defaulted);
			Assert.True(config.ScreenSaver.Enabled);
			Assert.Equal(180, config.ScreenSaver.IdleTimeInSeconds);
			Assert.Equal("Dodirni ekran", config.ScreenSaver.Text);
			Assert.Equal("White", config.ScreenSaver.TextColor);
			Assert.Equal(10, config.ScreenSaver.MoveIntervalInSeconds);
		}

		[Fact]
		public void Section_is_read_from_json_and_missing_keys_keep_defaults()
		{
			var path = Path.Combine(Directory.CreateTempSubdirectory("toppos-screensaver-").FullName, "app-configuration.json");
			try {
				File.WriteAllText(path, """
					{ "ScreenSaver": { "Enabled": false, "IdleTimeInSeconds": 300, "Text": "Dodirni ekran\nTouch the screen" } }
					""");

				var config = Utility.ReadConfiguration<AppConfiguration>(path, out var exception);

				Assert.Null(exception);
				Assert.False(config!.ScreenSaver.Enabled);
				Assert.Equal(300, config.ScreenSaver.IdleTimeInSeconds);
				Assert.Equal("Dodirni ekran\nTouch the screen", config.ScreenSaver.Text);
				Assert.Equal("White", config.ScreenSaver.TextColor);
				Assert.Equal(10, config.ScreenSaver.MoveIntervalInSeconds);
			}
			finally {
				Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
			}
		}

		/// <summary>
		/// Pogrešan tip vrednosti (portal, ručna izmena) ne obara čitanje celog config-a — kiosk bi inače bio u petlji
		/// restarta na svim paketomatima kojima je config poslat; vrednost ostaje podrazumevana, uz upozorenje.
		/// </summary>
		[Theory]
		[InlineData("\"Enabled\": null", "ScreenSaver.Enabled")]
		[InlineData("\"Enabled\": \"false\"", "ScreenSaver.Enabled")]
		[InlineData("\"IdleTimeInSeconds\": null", "ScreenSaver.IdleTimeInSeconds")]
		[InlineData("\"IdleTimeInSeconds\": \"300\"", "ScreenSaver.IdleTimeInSeconds")]
		[InlineData("\"IdleTimeInSeconds\": 180.5", "ScreenSaver.IdleTimeInSeconds")]
		[InlineData("\"MoveIntervalInSeconds\": true", "ScreenSaver.MoveIntervalInSeconds")]
		[InlineData("\"Text\": null", "ScreenSaver.Text")]
		[InlineData("\"Text\": 5", "ScreenSaver.Text")]
		[InlineData("\"TextColor\": []", "ScreenSaver.TextColor")]
		public void Wrong_value_type_does_not_break_reading_of_configuration(string screenSaverValue, string reportedKey)
		{
			var config = Read($$"""{ "General": { "OperationTimeout": 30000 }, "ScreenSaver": { "Text": "Dodirni", {{screenSaverValue}} } }""");

			Assert.Equal(30000, config.General.OperationTimeout);
			var warnings = config.ScreenSaver.Normalize(_ => true);
			Assert.Contains(warnings, warning => warning.StartsWith(reportedKey + " je "));
			Assert.Single(warnings);
			Assert.True(config.ScreenSaver.Enabled);
			Assert.Equal(180, config.ScreenSaver.IdleTimeInSeconds);
			Assert.Equal(10, config.ScreenSaver.MoveIntervalInSeconds);
			Assert.Equal("White", config.ScreenSaver.TextColor);
		}

		[Theory]
		[InlineData("[]")]
		[InlineData("\"da\"")]
		public void Section_that_is_not_an_object_gets_defaults_with_warning(string section)
		{
			var config = Read($$"""{ "ScreenSaver": {{section}} }""");

			Assert.Single(config.ScreenSaver.Normalize(_ => true));
			Assert.True(config.ScreenSaver.Enabled);
			Assert.Equal(180, config.ScreenSaver.IdleTimeInSeconds);
		}

		[Fact]
		public void Null_section_is_defaulted_like_a_missing_one()
		{
			var config = Read("""{ "General": {}, "Locker": {}, "TopPosService": {}, "PosTerminal": {}, "BarcodeScanner": {}, "ScreenSaver": null }""");

			Assert.Contains("ScreenSaver", config.NormalizeAndValidate());
			Assert.True(config.ScreenSaver.Enabled);
		}

		private static AppConfiguration Read(string json)
		{
			var path = Path.Combine(Directory.CreateTempSubdirectory("toppos-screensaver-").FullName, "app-configuration.json");
			try {
				File.WriteAllText(path, json);
				var config = Utility.ReadConfiguration<AppConfiguration>(path, out var exception);
				Assert.Null(exception);
				return config!;
			}
			finally {
				Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
			}
		}

		[Fact]
		public void Valid_settings_are_kept()
		{
			var settings = new ScreenSaverConfiguration { IdleTimeInSeconds = 30, MoveIntervalInSeconds = 60, Text = "Dodirni ekran", TextColor = "Orange" };

			Assert.Empty(settings.Normalize(_ => true));
			Assert.Equal(30, settings.IdleTimeInSeconds);
			Assert.Equal(60, settings.MoveIntervalInSeconds);
			Assert.Equal("Orange", settings.TextColor);
		}

		/// <summary>Greška u config-u ne gasi čuvar: vrednost se zamenjuje podrazumevanom, uz upozorenje.</summary>
		[Theory]
		[InlineData(nameof(ScreenSaverConfiguration.IdleTimeInSeconds))]
		[InlineData(nameof(ScreenSaverConfiguration.MoveIntervalInSeconds))]
		[InlineData(nameof(ScreenSaverConfiguration.Text))]
		[InlineData(nameof(ScreenSaverConfiguration.TextColor))]
		public void Invalid_value_is_replaced_by_default_and_reported(string field)
		{
			var settings = new ScreenSaverConfiguration();
			switch (field) {
				case nameof(ScreenSaverConfiguration.IdleTimeInSeconds): settings.IdleTimeInSeconds = 29; break;
				case nameof(ScreenSaverConfiguration.MoveIntervalInSeconds): settings.MoveIntervalInSeconds = 61; break;
				case nameof(ScreenSaverConfiguration.Text): settings.Text = " "; break;
				case nameof(ScreenSaverConfiguration.TextColor): settings.TextColor = "nije-boja"; break;
			}

			var warnings = settings.Normalize(color => color == "White");

			Assert.Contains(warnings, warning => warning.Contains($"ScreenSaver.{field}"));
			Assert.Single(warnings);
			Assert.True(settings.Enabled);
			Assert.Equal(180, settings.IdleTimeInSeconds);
			Assert.Equal(10, settings.MoveIntervalInSeconds);
			Assert.Equal("Dodirni ekran", settings.Text);
			Assert.Equal("White", settings.TextColor);
		}

		/// <summary>Portal ima polje teksta u jednom redu: operater kuca „\n" (dva znaka), a kiosk to prikazuje kao novi red.</summary>
		[Fact]
		public void Typed_backslash_n_becomes_new_line()
		{
			var config = Read("""{ "ScreenSaver": { "Text": "Dodirni ekran\\nTouch the screen" } }""");
			Assert.Equal("Dodirni ekran\\nTouch the screen", config.ScreenSaver.Text);

			Assert.Empty(config.ScreenSaver.Normalize(_ => true));
			Assert.Equal("Dodirni ekran\nTouch the screen", config.ScreenSaver.Text);
		}

		[Fact]
		public void Too_long_text_is_replaced()
		{
			var settings = new ScreenSaverConfiguration { Text = new string('x', ScreenSaverConfiguration.MaxTextLength + 1) };

			Assert.Single(settings.Normalize(_ => true));
			Assert.Equal("Dodirni ekran", settings.Text);
		}

		[Fact]
		public void Shows_after_idle_time_when_allowed()
		{
			var (screenSaver, time) = Create();
			screenSaver.SetAllowed(true);

			time.Advance(__idle - TimeSpan.FromSeconds(1));
			screenSaver.Tick();
			Assert.False(screenSaver.IsShown);

			time.Advance(TimeSpan.FromSeconds(1));
			screenSaver.Tick();
			Assert.True(screenSaver.IsShown);
		}

		[Fact]
		public void Does_not_show_when_not_allowed()
		{
			var (screenSaver, time) = Create();

			time.Advance(__idle * 2);
			screenSaver.Tick();

			Assert.False(screenSaver.IsShown);
		}

		[Fact]
		public void Does_not_show_when_disabled()
		{
			var (screenSaver, time) = Create(new ScreenSaverConfiguration { Enabled = false });
			screenSaver.SetAllowed(true);

			time.Advance(__idle * 2);
			screenSaver.Tick();

			Assert.False(screenSaver.IsShown);
		}

		[Fact]
		public void Activity_hides_and_restarts_idle_time()
		{
			var (screenSaver, time) = Create();
			screenSaver.SetAllowed(true);
			time.Advance(__idle);
			screenSaver.Tick();
			Assert.True(screenSaver.IsShown);

			screenSaver.NotifyActivity();
			Assert.False(screenSaver.IsShown);

			time.Advance(__idle - TimeSpan.FromSeconds(1));
			screenSaver.Tick();
			Assert.False(screenSaver.IsShown);
			time.Advance(TimeSpan.FromSeconds(1));
			screenSaver.Tick();
			Assert.True(screenSaver.IsShown);
		}

		[Fact]
		public void Activity_before_idle_time_postpones_it()
		{
			var (screenSaver, time) = Create();
			screenSaver.SetAllowed(true);

			time.Advance(__idle - TimeSpan.FromSeconds(1));
			screenSaver.NotifyActivity();
			time.Advance(TimeSpan.FromSeconds(1));
			screenSaver.Tick();

			Assert.False(screenSaver.IsShown);
		}

		/// <summary>Kiosk više nije slobodan (tok, status uređaja): prikazan čuvar se gasi, a novi se ne pali.</summary>
		[Fact]
		public void Disallowing_hides_and_allowing_restarts_idle_time()
		{
			var (screenSaver, time) = Create();
			screenSaver.SetAllowed(true);
			time.Advance(__idle);
			screenSaver.Tick();
			Assert.True(screenSaver.IsShown);

			screenSaver.SetAllowed(false);
			Assert.False(screenSaver.IsShown);
			time.Advance(__idle * 2);
			screenSaver.Tick();
			Assert.False(screenSaver.IsShown);

			// Rok teče od povratka na slobodan kiosk, ne od poslednje aktivnosti pre toka.
			screenSaver.SetAllowed(true);
			screenSaver.Tick();
			Assert.False(screenSaver.IsShown);
			time.Advance(__idle);
			screenSaver.Tick();
			Assert.True(screenSaver.IsShown);
		}

		[Fact]
		public void Text_moves_after_move_interval()
		{
			var (screenSaver, time) = Create();
			screenSaver.SetAllowed(true);
			time.Advance(__idle);
			screenSaver.Tick();
			var first = (screenSaver.TextX, screenSaver.TextY);

			time.Advance(__move - TimeSpan.FromSeconds(1));
			screenSaver.Tick();
			Assert.Equal(first, (screenSaver.TextX, screenSaver.TextY));

			time.Advance(TimeSpan.FromSeconds(1));
			screenSaver.Tick();
			Assert.NotEqual(first, (screenSaver.TextX, screenSaver.TextY));
			Assert.InRange(screenSaver.TextX, 0, 1);
			Assert.InRange(screenSaver.TextY, 0, 1);
		}

		private static (ScreenSaverViewModel, ManualTime) Create(ScreenSaverConfiguration? settings = null)
		{
			var time = new ManualTime();
			return (new ScreenSaverViewModel(settings ?? new ScreenSaverConfiguration(), null, time, new Random(7)), time);
		}

#if DEBUG
		/// <summary>Skener nije dodir ekrana: svaki barkod se javlja kao aktivnost, i kad ga trenutni ekran ne prima.</summary>
		[Fact]
		public async Task Scanned_barcode_is_reported_even_when_no_page_accepts_it()
		{
			var scanner = new BarcodeScannerClient(new BarcodeScannerConfiguration {
															ComPort = new ComPortConfiguration { PortName = "COM250", BaudRate = 9600, DataBits = 8, Parity = "None" },
															MinimumBarcodeLength = 1,
														},
														null, CancellationToken.None);
			int received = 0;
			scanner.OnBarcodeReceived = () => received++;

			await scanner.SimulateBarcodeAsync("123");

			Assert.Equal(1, received);
		}
#endif

		/// <summary>Vreme koje se pomera samo iz testa.</summary>
		private sealed class ManualTime : TimeProvider
		{
			private long _ticks = TimeSpan.TicksPerDay;

			public override long TimestampFrequency => TimeSpan.TicksPerSecond;

			public override long GetTimestamp() => _ticks;

			public void Advance(TimeSpan time) => _ticks += time.Ticks;
		}
	}
}
