using System.Text.Json.Nodes;
using TopPos.DeviceDiscovery;
using TopPos.Platform;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>v4: upis nađenih uređaja u konfiguraciju (<c>--write</c>, <c>--detect-apply</c>).</summary>
	public sealed class ConfigurationWriterTests : IDisposable
	{
		private static readonly DateTime __now = new(2026, 12, 1, 18, 30, 0);

		private const string Original = """
			{
			  "General": { "OperationTimeout": 60, "CurrencyDisplayName": "дин." },
			  "Locker": {
			    "LockerId": "PKT-112",
			    "LockerBoxCount": 48,
			    "ControllerType": "NCU24L",
			    "ComPort": { "PortName": "", "BaudRate": 115200, "DataBits": 8, "StopBits": 1, "Parity": "None" },
			    "TcpController": { "IpAddress": "192.168.0.178", "Port": 4001 }
			  },
			  "PosTerminal": {
			    "TerminalInstalled": true,
			    "ComPort": { "PortName": "/dev/serial/by-id/UPISATI-POS", "BaudRate": 9600, "DataBits": 8, "StopBits": 1, "Parity": "None" },
			    "WaitForAckTimeout": 5000
			  },
			  "BarcodeScanner": {
			    "ComPort": { "PortName": "/dev/serial/by-id/UPISATI-SKENER", "BaudRate": 9600, "DataBits": 8, "StopBits": 1, "Parity": "None" },
			    "MinimumBarcodeLength": 2
			  }
			}
			""";

		private readonly string _dir = Directory.CreateTempSubdirectory("toppos-config-").FullName;
		private readonly string _config;

		public ConfigurationWriterTests()
		{
			_config = Path.Combine(_dir, "app-configuration.json");
			File.WriteAllText(_config, Original);
		}

		public void Dispose() => Directory.Delete(_dir, recursive: true);

		[Fact]
		public void Found_devices_are_written_and_the_rest_of_the_file_is_kept()
		{
			var report = Report(
				new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 115200, "/dev/ttyS3", "uart"),
				new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", "/dev/serial/by-id/usb-Honeywell-if00", 9600, "/dev/ttyACM0", "usb"),
				new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:4001", null, "00:14:97:0A:0B:0C", "tcp"));

			var update = ConfigurationWriter.Apply(_config, report, __now);

			var json = JsonNode.Parse(File.ReadAllText(_config))!;
			Assert.Equal("/dev/ttyS3", (string?) json["PosTerminal"]!["ComPort"]!["PortName"]);
			Assert.Equal(115200, (int) json["PosTerminal"]!["ComPort"]!["BaudRate"]!);
			Assert.Equal("/dev/serial/by-id/usb-Honeywell-if00", (string?) json["BarcodeScanner"]!["ComPort"]!["PortName"]);
			Assert.Equal("192.168.0.50", (string?) json["Locker"]!["TcpController"]!["IpAddress"]);
			// Samo ono što se promenilo (brzina skenera i port kontrolera su isti).
			Assert.Equal(["PosTerminal.ComPort.PortName", "PosTerminal.ComPort.BaudRate", "BarcodeScanner.ComPort.PortName", "Locker.TcpController.IpAddress"],
						 update.Changes.Select(c => c.Path));
			Assert.Equal(new ConfigurationChange("PosTerminal.ComPort.PortName", "/dev/serial/by-id/UPISATI-POS", "/dev/ttyS3"), update.Changes[0]);
			// Ostatak fajla isti: druga svojstva, redosled i ćirilica.
			var before = JsonNode.Parse(Original)!;
			Assert.True(JsonNode.DeepEquals(before["General"], json["General"]));
			Assert.Equal(["LockerId", "LockerBoxCount", "ControllerType", "ComPort", "TcpController"], json["Locker"]!.AsObject().Select(p => p.Key));
			Assert.Contains("дин.", File.ReadAllText(_config));
			// Rezervna kopija sa prethodnim sadržajem.
			Assert.Equal(_config + ".20261201-183000.bak", update.BackupPath);
			Assert.Equal(Original, File.ReadAllText(update.BackupPath!));
		}

		[Fact]
		public void Serial_controller_sets_type_and_port()
		{
			var update = ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.LockController, "SerialDailyExpress", "/dev/serial/by-id/usb-FTDI-if00", 9600, "/dev/ttyUSB0", "usb")), __now);

			var locker = JsonNode.Parse(File.ReadAllText(_config))!["Locker"]!;
			Assert.Equal("SerialDailyExpress", (string?) locker["ControllerType"]);
			Assert.Equal("/dev/serial/by-id/usb-FTDI-if00", (string?) locker["ComPort"]!["PortName"]);
			Assert.Equal(9600, (int) locker["ComPort"]!["BaudRate"]!);
			Assert.Equal("192.168.0.178", (string?) locker["TcpController"]!["IpAddress"]);	// mrežni deo se ne dira
			Assert.Contains(update.Notes, note => note.Contains("POS terminal") && note.Contains("nije nađen"));
		}

		[Fact]
		public void Ambiguous_and_missing_devices_are_not_written()
		{
			var report = Report(
				new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", "/dev/ttyS1", 9600, "/dev/ttyS1", "uart"),
				new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", "/dev/ttyS2", 9600, "/dev/ttyS2", "uart"));

			var update = ConfigurationWriter.Apply(_config, report, __now);

			Assert.Empty(update.Changes);
			Assert.Null(update.BackupPath);
			Assert.Equal(Original, File.ReadAllText(_config));
			Assert.Single(Directory.GetFiles(_dir));	// bez kopije
			Assert.Contains(update.Notes, note => note.Contains("Barkod skener") && note.Contains("više mesta"));
		}

		[Fact]
		public void Interrupted_detection_and_missing_configuration_are_refused()
		{
			var interrupted = Report(new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 9600, "/dev/ttyS3", "uart"));
			interrupted.Interrupted = true;

			Assert.Throws<InvalidOperationException>(() => ConfigurationWriter.Apply(_config, interrupted, __now));
			Assert.Equal(Original, File.ReadAllText(_config));
			Assert.Throws<InvalidOperationException>(() => ConfigurationWriter.Apply(Path.Combine(_dir, "nema.json"), Report(), __now));
		}

		[Fact]
		public void Missing_port_section_is_created_as_8N1()
		{
			File.WriteAllText(_config, """{ "Locker": { "LockerId": "", "LockerBoxCount": 16 } }""");

			ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", "/dev/ttyS2", 9600, "/dev/ttyS2", "uart")), __now);

			var comPort = JsonNode.Parse(File.ReadAllText(_config))!["BarcodeScanner"]!["ComPort"]!;
			Assert.Equal("/dev/ttyS2", (string?) comPort["PortName"]);
			Assert.Equal(8, (int) comPort["DataBits"]!);
			Assert.Equal(1, (int) comPort["StopBits"]!);
			Assert.Equal("None", (string?) comPort["Parity"]);
		}

		[Fact]
		public void Chosen_controller_type_writes_only_the_port_and_keeps_the_type()
		{
			File.WriteAllText(_config, Original.Replace("\"ControllerType\": \"NCU24L\"", "\"ControllerType\": \"SerialDailyExpress\""));

			var update = ConfigurationWriter.Apply(_config, Report("SerialDailyExpress", new DetectedDevice(DeviceRole.LockController, "SerialDailyExpress", "/dev/serial/by-id/usb-FTDI-if00", 9600, "/dev/ttyUSB0", "usb")), __now);

			var locker = JsonNode.Parse(File.ReadAllText(_config))!["Locker"]!;
			Assert.Equal("SerialDailyExpress", (string?) locker["ControllerType"]);
			Assert.Equal("/dev/serial/by-id/usb-FTDI-if00", (string?) locker["ComPort"]!["PortName"]);
			Assert.DoesNotContain(update.Changes, change => change.Path == "Locker.ControllerType");
			Assert.DoesNotContain(update.Notes, note => note.StartsWith("Upozorenje"));
		}

		[Fact]
		public void Chosen_controller_type_other_than_configured_is_a_warning_and_not_written()
		{
			var update = ConfigurationWriter.Apply(_config, Report("Serial", new DetectedDevice(DeviceRole.LockController, "Serial", "/dev/ttyS0", 115200, "/dev/ttyS0", "uart")), __now);

			Assert.Equal("NCU24L", (string?) JsonNode.Parse(File.ReadAllText(_config))!["Locker"]!["ControllerType"]);
			Assert.Contains(update.Notes, note => note.Contains("Locker.ControllerType je NCU24L, a detekcija je tražila Serial"));
		}

		/// <summary>
		/// Izabran mrežni model uz serijski tip u konfiguraciji (tip se ne upisuje, pa kiosk i dalje otvara Locker.ComPort): skener
		/// nađen na tom portu se ne upisuje, a adresa mrežnog kontrolera da (njegov port je samo zadržan).
		/// </summary>
		[Fact]
		public void Kept_serial_controller_port_is_not_given_to_another_device()
		{
			File.WriteAllText(_config, Original.Replace("\"ControllerType\": \"NCU24L\"", "\"ControllerType\": \"Serial\"")
											   .Replace("\"PortName\": \"\", \"BaudRate\": 115200", "\"PortName\": \"/dev/ttyS0\", \"BaudRate\": 115200"));

			var update = ConfigurationWriter.Apply(_config, Report("NCU24L",
				new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", "/dev/ttyS0", 9600, "/dev/ttyS0", "uart"),
				new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:4001", null, null, "tcp")), __now);

			var json = JsonNode.Parse(File.ReadAllText(_config))!;
			Assert.Equal("/dev/serial/by-id/UPISATI-SKENER", (string?) json["BarcodeScanner"]!["ComPort"]!["PortName"]);
			Assert.Contains(update.Notes, note => note.StartsWith("Barkod skener") && note.Contains("ne upisuje se"));
			Assert.Equal("Serial", (string?) json["Locker"]!["ControllerType"]);
			Assert.Equal("/dev/ttyS0", (string?) json["Locker"]!["ComPort"]!["PortName"]);
			Assert.Equal("192.168.0.50", (string?) json["Locker"]!["TcpController"]!["IpAddress"]);
		}

		/// <summary>Bez izabranog modela tip se upisuje (mrežni), pa serijski port iz konfiguracije više nije zauzet.</summary>
		[Fact]
		public void Serial_port_of_controller_that_becomes_network_is_free()
		{
			File.WriteAllText(_config, Original.Replace("\"ControllerType\": \"NCU24L\"", "\"ControllerType\": \"Serial\"")
											   .Replace("\"PortName\": \"\", \"BaudRate\": 115200", "\"PortName\": \"/dev/ttyS0\", \"BaudRate\": 115200"));

			ConfigurationWriter.Apply(_config, Report(
				new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", "/dev/ttyS0", 9600, "/dev/ttyS0", "uart"),
				new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:4001", null, null, "tcp")), __now);

			var json = JsonNode.Parse(File.ReadAllText(_config))!;
			Assert.Equal("NCU24L", (string?) json["Locker"]!["ControllerType"]);
			Assert.Equal("/dev/ttyS0", (string?) json["BarcodeScanner"]!["ComPort"]!["PortName"]);
		}

		/// <summary>
		/// Upis kao root (detect.sh --write) dobija izabran model i od pozivaoca: izveštaj (piše ga toppos) bez njega ili sa
		/// drugim modelom se ne upisuje — inače bi upis promenio Locker.ControllerType.
		/// </summary>
		[Theory]
		[InlineData(null, "NCU24L")]
		[InlineData("NCU16L", "NCU24L")]
		[InlineData("NCU24L", null)]
		public void Apply_step_refuses_report_for_other_controller_type(string? reportType, string? chosenType)
		{
			string reportPath = Path.Combine(_dir, "izvestaj.json");
			File.WriteAllText(reportPath, Report(reportType, new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:4001", null, null, "tcp")).ToJson());
			string[] args = chosenType == null
				? ["--detect-apply", reportPath, "--config", _config]
				: ["--detect-apply", reportPath, "--config", _config, "--controller-type", chosenType];

			Assert.Equal(DetectionProgram.ExitRefused, DetectionProgram.Run(args));
			Assert.Equal(Original, File.ReadAllText(_config));
		}

		[Fact]
		public void Apply_step_writes_report_for_the_chosen_controller_type()
		{
			string reportPath = Path.Combine(_dir, "izvestaj.json");
			File.WriteAllText(reportPath, Report("NCU24L", new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:4001", null, null, "tcp")).ToJson());

			DetectionProgram.Run(["--detect-apply", reportPath, "--config", _config, "--controller-type", "NCU24L"]);

			Assert.Equal("192.168.0.50", (string?) JsonNode.Parse(File.ReadAllText(_config))!["Locker"]!["TcpController"]!["IpAddress"]);
		}

		[Theory]
		[InlineData("SerialDailyExpress", "Serial", "/dev/ttyS0")]			// serijski drugog modela
		[InlineData("NCU24L", "Serial", "/dev/ttyS0")]						// serijski uz mrežni model
		[InlineData("Serial", "NCU24L", "192.168.0.50:4001")]				// mrežni uz serijski model
		[InlineData("Kerong", "Serial", "/dev/ttyS0")]						// model koji detekcija ne zna
		public void Report_whose_controller_does_not_match_the_chosen_type_is_refused(string chosen, string type, string location)
		{
			var device = new DetectedDevice(DeviceRole.LockController, type, location, type == "Serial" ? 115200 : null, location, type == "Serial" ? "uart" : "tcp");

			Assert.Throws<InvalidOperationException>(() => ConfigurationWriter.Apply(_config, Report(chosen, device), __now));
			Assert.Equal(Original, File.ReadAllText(_config));
		}

		[Fact]
		public void Door_count_that_does_not_fit_the_controller_type_is_a_warning()
		{
			File.WriteAllText(_config, """{ "Locker": { "LockerId": "PKT-1", "LockerBoxCount": 240, "ControllerType": "NCU24L" } }""");

			var update = ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.LockController, "Serial", "/dev/ttyS0", 115200, "/dev/ttyS0", "uart")), __now);

			Assert.Contains(update.Notes, note => note.StartsWith("Upozorenje: Locker.LockerBoxCount (240)"));
		}

		[LinuxFact]
		public void File_mode_is_kept()
		{
			File.SetUnixFileMode(_config, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

			var update = ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 9600, "/dev/ttyS3", "uart")), __now);

			Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(_config));
			Assert.Equal(File.GetUnixFileMode(_config), File.GetUnixFileMode(update.BackupPath!));
		}

		[Fact]
		public void Report_survives_json_for_the_root_write_step()
		{
			var report = Report(
				new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 9600, "/dev/ttyS3", "uart"),
				new DetectedDevice(DeviceRole.LockController, "NCU16L", "10.0.0.7:4001", null, null, "tcp"));
			report.Notes.Add("BU 10.0.0.9: radni port odbija vezu.");
			report.Skipped[DeviceRole.BarcodeScanner] = "razlog";
			report.Attempts.Add(new ProbeAttempt(DeviceRole.PosTerminal, "/dev/ttyS3", 9600, SerialProbeResult.Found, "dnevnik"));

			var copy = DetectionReport.FromJson(report.ToJson());

			Assert.Equal(report.ToText(), copy.ToText());
			Assert.Equal(report.ExitCode, copy.ExitCode);
			Assert.Equal(report.Devices, copy.Devices);
			Assert.Throws<InvalidOperationException>(() => DetectionReport.FromJson("{ nije json"));
		}

		[Fact]
		public void Write_and_apply_arguments_are_parsed()
		{
			Assert.True(DetectionCommandLine.ParseDetect(["--detect", "--write"]).Write);
			Assert.False(DetectionCommandLine.ParseDetect(["--detect"]).Write);
			Assert.Equal(new ApplyRequest("/tmp/r.json", null, false), DetectionCommandLine.ParseApply(["--detect-apply", "/tmp/r.json"]));
			Assert.Equal(new ApplyRequest("/tmp/r.json", "/etc/a.json", true),
						 DetectionCommandLine.ParseApply(["--detect-apply", "/tmp/r.json", "--config", "/etc/a.json", "--json"]));
			Assert.True(DetectionCommandLine.IsDetection(["--detect-apply", "/tmp/r.json"]));
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseApply(["--detect-apply"]));
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseApply(["--detect-apply", "/tmp/r.json", "--serial", "x"]));
			Assert.Equal(new ApplyRequest("/tmp/r.json", null, false, "NCU16L"),
						 DetectionCommandLine.ParseApply(["--detect-apply", "/tmp/r.json", "--controller-type", "NCU16L"]));
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseApply(["--detect-apply", "/tmp/r.json", "--controller-type", "Kerong"]));
		}

		// ---- vrednosti iz izveštaja (piše ga proces korisnika toppos, upisuje root) ----

		public static TheoryData<DetectedDevice> InvalidDevices => [
			new DetectedDevice(DeviceRole.LockController, "NCU99", "192.168.0.50:4001", null, null, "tcp"),
			new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:70000", null, null, "tcp"),
			new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0:4001", null, null, "tcp"),
			new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:abc", null, null, "tcp"),
			new DetectedDevice(DeviceRole.LockController, "Serial", "/dev/ttyS0", 4800, "/dev/ttyS0", "uart"),
			new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS0\n\"Locker\": {}", 9600, null, "uart"),
			new DetectedDevice(DeviceRole.PosTerminal, "BarcodeScanner", "/dev/ttyS0", 9600, null, "uart"),
			new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", " ", 9600, null, "uart"),
		];

		[Theory]
		[MemberData(nameof(InvalidDevices))]
		public void Invalid_report_values_are_refused_before_any_change(DetectedDevice device)
		{
			Assert.Throws<InvalidOperationException>(() => ConfigurationWriter.Apply(_config, Report(device), __now));

			Assert.Equal(Original, File.ReadAllText(_config));
			Assert.Single(Directory.GetFiles(_dir));	// bez kopije
		}

		[Fact]
		public void Found_device_is_not_given_a_port_that_another_role_keeps()
		{
			// Skener nije nađen i zadržava svoj port iz konfiguracije; POS nađen na istom portu se ne upisuje.
			var update = ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/serial/by-id/UPISATI-SKENER", 9600, null, "usb")), __now);

			Assert.Empty(update.Changes);
			Assert.Contains(update.Notes, note => note.StartsWith("POS terminal: ne upisuje se") && note.Contains("Barkod skener"));
		}

		[Fact]
		public void Serial_controller_after_a_network_one_gets_full_port_settings()
		{
			File.WriteAllText(_config, """{ "Locker": { "LockerId": "PKT-1", "LockerBoxCount": 16, "ControllerType": "NCU24L", "ComPort": { "PortName": "" } } }""");

			ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.LockController, "Serial", "/dev/ttyS0", 115200, "/dev/ttyS0", "uart")), __now);

			var comPort = JsonNode.Parse(File.ReadAllText(_config))!["Locker"]!["ComPort"]!;
			Assert.Equal(115200, (int) comPort["BaudRate"]!);
			Assert.Equal(8, (int) comPort["DataBits"]!);	// bez ovoga 0: SerialPort se ne otvara
			Assert.Equal(1, (int) comPort["StopBits"]!);
			Assert.Equal("None", (string?) comPort["Parity"]);
		}

		[Fact]
		public void Controller_on_an_address_claimed_by_two_bu_modules_is_not_written()
		{
			var report = Report(new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.50:4001", null, null, "tcp"));
			report.ControllerAddressConflict = true;

			var copy = DetectionReport.FromJson(report.ToJson());
			var update = ConfigurationWriter.Apply(_config, copy, __now);

			Assert.Equal(DeviceStatus.Ambiguous, copy.StatusOf(DeviceRole.LockController));
			Assert.Empty(update.Changes);
			Assert.Equal(Original, File.ReadAllText(_config));
		}

		[LinuxFact]
		public void Configuration_behind_a_symbolic_link_is_refused()
		{
			string real = Path.Combine(_dir, "stvarna.json");
			File.Move(_config, real);
			File.CreateSymbolicLink(_config, real);

			Assert.Throws<InvalidOperationException>(() => ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 9600, "/dev/ttyS3", "uart")), __now));
			Assert.Equal(Original, File.ReadAllText(real));
		}

		[LinuxFact]
		public void Write_replaces_the_file_atomically_and_leaves_no_temporary_files()
		{
			long inodeBefore = Inode(_config);

			ConfigurationWriter.Apply(_config, Report(new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 9600, "/dev/ttyS3", "uart")), __now);

			Assert.NotEqual(inodeBefore, Inode(_config));	// nov fajl preko starog (rename), ne skraćen stari
			Assert.Equal(2, Directory.GetFiles(_dir).Length);	// konfiguracija i .bak, bez .tmp
		}

		private static long Inode(string path)
		{
			var stat = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("stat", ["-c", "%i", path]) { RedirectStandardOutput = true })!;
			string output = stat.StandardOutput.ReadToEnd();
			stat.WaitForExit();
			return long.Parse(output.Trim());
		}

		private DetectionReport Report(params DetectedDevice[] devices) => Report(null, devices);

		private DetectionReport Report(string? controllerType, params DetectedDevice[] devices)
		{
			var report = new DetectionReport { ConfigPath = _config, ControllerType = controllerType, SerialPorts = [new SerialPortInfo("/dev/ttyS0", "/dev/ttyS0", "uart")] };
			report.Devices.AddRange(devices);
			return report;
		}
	}
}