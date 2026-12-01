using TopPos.DeviceDiscovery;
using TopPos.Platform;
using TopPos.Platform.Linux;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>v4: detekcija uređaja (<c>--detect</c>) — argumenti, redosled proba, spisak serijskih portova, podproces probe.</summary>
	public sealed class DeviceDetectionTests : IDisposable
	{
		private readonly string _dir = Path.Combine(Path.GetTempPath(), $"toppos-detect-{Guid.NewGuid():N}");

		public void Dispose()
		{
			if (Directory.Exists(_dir)) {
				Directory.Delete(_dir, recursive: true);
			}
		}

		// ---- argumenti ----

		[Fact]
		public void Detect_arguments_are_parsed()
		{
			var options = DetectionCommandLine.ParseDetect(["--detect", "--json", "--config", "/etc/x.json", "--serial", "/dev/ttyS0", "--serial", "/dev/ttyUSB0"]);

			Assert.True(options.Json);
			Assert.Equal("/etc/x.json", options.ConfigPath);
			Assert.Equal(["/dev/ttyS0", "/dev/ttyUSB0"], options.SerialPorts);
		}

		[Theory]
		[InlineData("--write")]			// upis još ne postoji: nepoznat argument, ne tiho ignorisan
		[InlineData("--serial")]
		[InlineData("--config", "--json")]
		public void Wrong_detect_arguments_are_rejected(params string[] rest)
			=> Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseDetect(["--detect", .. rest]));

		[Fact]
		public void Probe_arguments_round_trip()
		{
			var request = new SerialProbeRequest(SerialProbeKind.BarcodeScanner, "/dev/serial/by-id/usb-x", 115200, "/etc/toppos-kiosk/app-configuration.json");

			Assert.Equal(new SerialProbeInvocation(request, 4321), DetectionCommandLine.ParseProbe(DetectionCommandLine.ProbeArguments(request, 4321)));
			Assert.True(DetectionCommandLine.IsDetection(DetectionCommandLine.ProbeArguments(request, 4321)));
		}

		[Theory]
		[InlineData("--detect-probe", "Printer", "--port", "x", "--baud", "9600", "--parent", "1")]
		[InlineData("--detect-probe", "Pos", "--port", "x", "--parent", "1")]
		[InlineData("--detect-probe", "Pos", "--port", "x", "--baud", "0", "--parent", "1")]
		[InlineData("--detect-probe", "5", "--port", "x", "--baud", "9600", "--parent", "1")]
		[InlineData("--detect-probe", "Pos", "--port", "x", "--baud", "9600")]	// samo iz --detect (PID roditelja)
		[InlineData("--detect-probe", "Pos", "--port", "x", "--baud", "9600", "--parent", "-5")]
		public void Wrong_probe_arguments_are_rejected(params string[] args)
			=> Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseProbe(args));

		[Fact]
		public void Kiosk_arguments_are_not_detection()
		{
			Assert.False(DetectionCommandLine.IsDetection([]));
			Assert.False(DetectionCommandLine.IsDetection(["--something"]));
		}

		// ---- redosled i ishodi ----

		[Fact]
		public async Task Pos_is_searched_first_and_its_port_is_skipped_for_the_scanner()
		{
			var runner = new FakeRunner(r => (r.Kind, r.Port, r.BaudRate) switch {
				(SerialProbeKind.Pos, "/dev/ttyS3", 115200) => SerialProbeResult.Found,
				(SerialProbeKind.BarcodeScanner, "/dev/ttyS2", 9600) => SerialProbeResult.Found,
				_ => SerialProbeResult.NotFound,
			});
			var ports = Ports("/dev/ttyS2", "/dev/ttyS3", "/dev/ttyS4");

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(ports, "/etc/a.json", CancellationToken.None);

			Assert.Equal([
				"Pos /dev/ttyS2 9600", "Pos /dev/ttyS2 115200", "Pos /dev/ttyS3 9600", "Pos /dev/ttyS3 115200",
				"Pos /dev/ttyS4 9600", "Pos /dev/ttyS4 115200",
				"BarcodeScanner /dev/ttyS2 9600", "BarcodeScanner /dev/ttyS4 9600", "BarcodeScanner /dev/ttyS4 115200",
				"Serial /dev/ttyS4 115200", "Serial /dev/ttyS4 9600", "SerialDailyExpress /dev/ttyS4 115200", "SerialDailyExpress /dev/ttyS4 9600",
			], runner.Calls);
			Assert.All(runner.Requests, r => Assert.Equal("/etc/a.json", r.ConfigPath));
			Assert.Equal(new DetectedDevice(DeviceRole.PosTerminal, "POS", "/dev/ttyS3", 115200, "/dev/ttyS3", "uart"),
						 Assert.Single(report.Devices, d => d.Role == DeviceRole.PosTerminal));
			Assert.Equal(DeviceStatus.Found, report.StatusOf(DeviceRole.BarcodeScanner));
			Assert.Equal(DeviceStatus.Skipped, report.StatusOf(DeviceRole.LockController));	// bez mrežne pretrage (nije data)
			Assert.Contains("mreža nije pretražena", report.Skipped[DeviceRole.LockController]);
			Assert.Equal(1, report.ExitCode);
		}

		[Fact]
		public async Task Serial_controller_is_found_on_a_free_port_with_its_type()
		{
			var runner = new FakeRunner(r => (r.Kind, r.Port, r.BaudRate) switch {
				(SerialProbeKind.Pos, "/dev/ttyS3", 9600) => SerialProbeResult.Found,
				(SerialProbeKind.BarcodeScanner, "/dev/ttyS2", 9600) => SerialProbeResult.Found,
				(SerialProbeKind.SerialDailyExpress, "/dev/ttyUSB0", 9600) => SerialProbeResult.Found,
				_ => SerialProbeResult.NotFound,
			});
			var ports = Ports("/dev/ttyS2", "/dev/ttyS3", "/dev/ttyUSB0");

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(ports, null, CancellationToken.None);

			Assert.Equal(new DetectedDevice(DeviceRole.LockController, "SerialDailyExpress", "/dev/ttyUSB0", 9600, "/dev/ttyUSB0", "uart"),
						 Assert.Single(report.Devices, d => d.Role == DeviceRole.LockController));
			Assert.Equal(0, report.ExitCode);
			Assert.Contains("/dev/ttyUSB0, 9600, SerialDailyExpress", report.ToText());
			// Kontroler se traži samo na portu koji je ostao slobodan posle POS-a i skenera.
			Assert.DoesNotContain(runner.Requests, r => r.Kind is SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress && r.Port != "/dev/ttyUSB0");
		}

		[Fact]
		public async Task Controller_answering_both_serial_protocols_is_ambiguous()
		{
			var runner = new FakeRunner(r => r.Kind is SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress ? SerialProbeResult.Found : SerialProbeResult.NotFound);

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyS0"), null, CancellationToken.None);

			Assert.Equal(DeviceStatus.Ambiguous, report.StatusOf(DeviceRole.LockController));
			Assert.Equal(["Serial", "SerialDailyExpress"], report.Devices.Where(d => d.Role == DeviceRole.LockController).Select(d => d.Type));
		}

		[Fact]
		public async Task Port_that_does_not_open_is_not_probed_for_the_second_controller_type()
		{
			var runner = new FakeRunner(r => r.Kind == SerialProbeKind.Serial ? SerialProbeResult.PortUnavailable : SerialProbeResult.NotFound);

			await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyS0"), null, CancellationToken.None);

			Assert.Equal(["Serial /dev/ttyS0 115200"], runner.Calls.Where(c => c.StartsWith("Serial", StringComparison.Ordinal)));
		}

		[Fact]
		public async Task Failed_probe_at_one_speed_does_not_skip_the_other_speed_or_type()
		{
			var runner = new FakeRunner(r => (r.Kind, r.BaudRate) switch {
				(SerialProbeKind.Serial, 115200) => SerialProbeResult.Failed,
				(SerialProbeKind.SerialDailyExpress, 9600) => SerialProbeResult.Found,
				_ => SerialProbeResult.NotFound,
			});

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyUSB0"), null, CancellationToken.None);

			Assert.Equal(["Serial /dev/ttyUSB0 115200", "Serial /dev/ttyUSB0 9600", "SerialDailyExpress /dev/ttyUSB0 115200", "SerialDailyExpress /dev/ttyUSB0 9600"],
						 runner.Calls.Where(c => c.StartsWith("Serial", StringComparison.Ordinal)));
			Assert.Equal("SerialDailyExpress", Assert.Single(report.Devices).Type);
		}

		// ---- okviri kontrolera ----

		[Fact]
		public void Controller_probes_send_only_the_status_request_of_their_protocol()
		{
			Assert.Equal([0x02, 0x01, 0xDD, 0x00, 0x00, 0x00, 0x00, 0x03], SerialProbes.SerialStatusRequest);
			Assert.Equal([0x02, 0x00, 0xDD, 0xFF, 0x00, 0x00, 0x00, 0x03], SerialProbes.DailyExpressStatusRequest);
		}

		[Fact]
		public void Serial_status_response_must_answer_DD_for_module_one()
		{
			byte[] valid = [0x06, 0x01, 0xDD, 0, 0, 0, 0, 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0x06, 0x01, 0xDD, 0, 0, 0, 0, 0x03];
			Assert.True(SerialProbes.IsSerialStatusResponse(valid));

			Assert.False(SerialProbes.IsSerialStatusResponse(With(valid, 2, 0xBB)));		// odgovor na drugu komandu
			Assert.False(SerialProbes.IsSerialStatusResponse(With(valid, 18, 0xBB)));
			Assert.False(SerialProbes.IsSerialStatusResponse(With(valid, 1, 0x09)));		// drugi modul
			Assert.False(SerialProbes.IsSerialStatusResponse(With(valid, 16, 0x15)));		// NAK umesto ACK
			Assert.False(SerialProbes.IsSerialStatusResponse(valid.AsSpan(0, 23)));
		}

		[Fact]
		public void DailyExpress_status_response_must_answer_DD_from_address_zero()
		{
			byte[] valid = [0x06, 0x00, 0xDD, 0xFF, 0, 0, 0, 0x03, 0, 0, 0, 0, 0, 0, 0, 0];
			Assert.True(SerialProbes.IsDailyExpressStatusResponse(valid));

			// Dva spojena odgovora na BB (status jednih vrata) imaju iste markere kao odgovor na DD.
			byte[] twoSingleDoorAnswers = [0x06, 0x00, 0xBB, 0x01, 0x00, 0, 0, 0x03, 0x06, 0x00, 0xBB, 0x02, 0x00, 0, 0, 0x03];
			Assert.False(SerialProbes.IsDailyExpressStatusResponse(twoSingleDoorAnswers));
			Assert.False(SerialProbes.IsDailyExpressStatusResponse(With(valid, 1, 0x01)));		// druga adresa
			Assert.False(SerialProbes.IsDailyExpressStatusResponse(With(valid, 7, 0x00)));		// bez ETX
			Assert.False(SerialProbes.IsDailyExpressStatusResponse(valid.AsSpan(0, 15)));
		}

		[Fact]
		public async Task Same_device_on_two_ports_is_ambiguous()
		{
			var runner = new FakeRunner(r => r.Kind == SerialProbeKind.BarcodeScanner ? SerialProbeResult.Found : SerialProbeResult.NotFound);

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyS0", "/dev/ttyS1"), null, CancellationToken.None);

			Assert.Equal(DeviceStatus.Ambiguous, report.StatusOf(DeviceRole.BarcodeScanner));
			Assert.Equal(DeviceStatus.NotFound, report.StatusOf(DeviceRole.PosTerminal));
			Assert.Contains("nađen na više mesta", report.ToText());
		}

		[Fact]
		public async Task Port_that_does_not_open_is_not_retried_at_other_speeds_but_timeout_is()
		{
			var runner = new FakeRunner(r => r.Port == "/dev/ttyS0" ? SerialProbeResult.PortUnavailable : SerialProbeResult.TimedOut);

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyS0", "/dev/ttyS1"), null, CancellationToken.None);

			Assert.Equal(["Pos /dev/ttyS0 9600", "Pos /dev/ttyS1 9600", "Pos /dev/ttyS1 115200"], runner.Calls.Take(3));
			Assert.Equal(DeviceStatus.NotFound, report.StatusOf(DeviceRole.PosTerminal));
		}

		[Fact]
		public async Task Role_whose_probes_all_failed_is_not_reported_as_absent()
		{
			var runner = new FakeRunner(r => r.Kind == SerialProbeKind.Pos ? SerialProbeResult.Failed : SerialProbeResult.NotFound);

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyS0", "/dev/ttyS1"), null, CancellationToken.None);

			Assert.Equal(DeviceStatus.ProbeFailed, report.StatusOf(DeviceRole.PosTerminal));
			Assert.Equal(DeviceStatus.NotFound, report.StatusOf(DeviceRole.BarcodeScanner));
			Assert.Equal(DetectionProgram.ExitRefused, report.ExitCode);
			Assert.Contains("nijedna proba nije izvršena", report.ToText());
		}

		[Theory]
		[InlineData("978", "978")]
		[InlineData(null, "941")]
		[InlineData("RSD", "941")]
		[InlineData("94", "941")]
		[InlineData("\u0002\u0005\u00aa\u0000\u0000\u0000\u0000\u0003", "941")]	// okvir otvaranja vrata u valuti iz konfiguracije
		public void Pos_probe_takes_only_a_three_digit_currency_from_configuration(string? configured, string expected)
		{
			var configuration = configured == null ? null : new PosTerminalConfiguration { InputV2 = new InputV2Configuration { AmountCurrency = configured } };

			var probe = SerialProbes.PosConfiguration(new SerialProbeRequest(SerialProbeKind.Pos, "/dev/ttyS0", 9600, null), configuration);

			Assert.Equal(expected, probe.InputV2!.AmountCurrency);
			Assert.Equal("/dev/ttyS0", probe.ComPort.PortName);
			Assert.False(probe.Logging!.Enabled);
		}

		[Fact]
		public async Task Report_json_has_status_per_role_and_no_probe_output()
		{
			var runner = new FakeRunner(_ => SerialProbeResult.NotFound, output: "TAJNI-DNEVNIK");

			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(Ports("/dev/ttyS0"), null, CancellationToken.None);
			string json = report.ToJson();

			Assert.Contains("\"PosTerminal\": \"NotFound\"", json);
			Assert.Contains("\"LockController\": \"Skipped\"", json);
			Assert.DoesNotContain("TAJNI-DNEVNIK", json);
		}

		// ---- spisak serijskih portova (Linux, sysfs) ----

		[Fact]
		public void Serial_ports_are_onboard_uarts_with_hardware_and_usb_ports()
		{
			string sys = Path.Combine(_dir, "sys");
			Tty(sys, "ttyS0", type: "4");
			Tty(sys, "ttyS1", type: "0");		// kernel rezervisao ime, hardvera nema
			Tty(sys, "ttyS10", type: "4");
			Tty(sys, "ttyS2", type: null);		// bez atributa: ne odbacuje se
			Tty(sys, "ttyUSB0", type: null);
			Tty(sys, "ttyACM0", type: null);
			Tty(sys, "tty1", type: null);
			Tty(sys, "ttySAC", type: "4");
			Tty(sys, "console", type: null);

			var ports = new LinuxSerialPorts(sys, Path.Combine(_dir, "dev")).List();

			string dev = Path.Combine(_dir, "dev");
			Assert.Equal([
				new SerialPortInfo(Path.Combine(dev, "ttyS0"), Path.Combine(dev, "ttyS0"), "uart"),
				new SerialPortInfo(Path.Combine(dev, "ttyS2"), Path.Combine(dev, "ttyS2"), "uart"),
				new SerialPortInfo(Path.Combine(dev, "ttyS10"), Path.Combine(dev, "ttyS10"), "uart"),
				new SerialPortInfo(Path.Combine(dev, "ttyACM0"), Path.Combine(dev, "ttyACM0"), "usb"),
				new SerialPortInfo(Path.Combine(dev, "ttyUSB0"), Path.Combine(dev, "ttyUSB0"), "usb"),
			], ports);
		}

		[LinuxFact]
		public void Usb_port_gets_its_stable_by_id_name()
		{
			string sys = Path.Combine(_dir, "sys");
			string dev = Path.Combine(_dir, "dev");
			Tty(sys, "ttyUSB0", type: null);
			Tty(sys, "ttyUSB1", type: null);
			string byId = Directory.CreateDirectory(Path.Combine(dev, "serial", "by-id")).FullName;
			File.CreateSymbolicLink(Path.Combine(byId, "usb-FTDI_FT232R_A1-if00-port0"), "../../ttyUSB1");

			var ports = new LinuxSerialPorts(sys, dev).List();

			Assert.Equal([
				new SerialPortInfo(Path.Combine(dev, "ttyUSB0"), Path.Combine(dev, "ttyUSB0"), "usb"),
				new SerialPortInfo(Path.Combine(byId, "usb-FTDI_FT232R_A1-if00-port0"), Path.Combine(dev, "ttyUSB1"), "usb"),
			], ports);
		}

		[Fact]
		public void No_sysfs_means_no_ports()
			=> Assert.Empty(new LinuxSerialPorts(Path.Combine(_dir, "nema"), Path.Combine(_dir, "dev")).List());

		// ---- podproces probe ----

		[LinuxFact]
		public async Task Probe_process_exit_code_is_the_result_and_its_output_is_kept()
		{
			var request = new SerialProbeRequest(SerialProbeKind.Pos, "/dev/ttyS0", 9600, null);

			Assert.Equal(SerialProbeResult.Found, (await Sh("echo proba-ok; exit 0").RunAsync(request, CancellationToken.None)).Result);
			Assert.Equal(SerialProbeResult.NotFound, (await Sh("exit 1").RunAsync(request, CancellationToken.None)).Result);
			var failed = await Sh("echo greska >&2; exit 2").RunAsync(request, CancellationToken.None);
			Assert.Equal(SerialProbeResult.Failed, failed.Result);
			Assert.Contains("greska", failed.Output);
			Assert.Equal(SerialProbeResult.PortUnavailable, (await Sh("exit 3").RunAsync(request, CancellationToken.None)).Result);
			// Argumenti probe stižu podprocesu ($1…)
			var echoed = await Sh("echo \"$@\"").RunAsync(request, CancellationToken.None);
			Assert.Contains($"--detect-probe Pos --port /dev/ttyS0 --baud 9600 --parent {Environment.ProcessId}", echoed.Output);
		}

		[LinuxFact]
		public async Task Probe_whose_output_is_held_by_a_leftover_child_does_not_block_detection()
		{
			// Podproces izađe, a njegov potomak drži izlaz otvorenim: čekanje kraja izlaza ne sme biti bez roka.
			var runner = new ProcessSerialProbeRunner("/bin/sh", ["-c", "sleep 30 & exit 0", "sh"], _ => TimeSpan.FromMilliseconds(500));
			var watch = System.Diagnostics.Stopwatch.StartNew();

			var outcome = await runner.RunAsync(new SerialProbeRequest(SerialProbeKind.Pos, "/dev/ttyS0", 9600, null), CancellationToken.None);

			Assert.NotEqual(SerialProbeResult.Found, outcome.Result);
			Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"trajalo {watch.Elapsed}");
		}

		[LinuxFact]
		public async Task Probe_process_that_hangs_is_killed_at_the_deadline()
		{
			var runner = new ProcessSerialProbeRunner("/bin/sh", ["-c", "sleep 60", "sh"], _ => TimeSpan.FromMilliseconds(500));
			var watch = System.Diagnostics.Stopwatch.StartNew();

			var outcome = await runner.RunAsync(new SerialProbeRequest(SerialProbeKind.Pos, "/dev/ttyS0", 9600, null), CancellationToken.None);

			Assert.Equal(SerialProbeResult.TimedOut, outcome.Result);
			Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"trajalo {watch.Elapsed}");
		}

		[Fact]
		public async Task Probe_program_that_cannot_start_fails()
		{
			var runner = new ProcessSerialProbeRunner(Path.Combine(_dir, "nema-programa"), [], _ => TimeSpan.FromSeconds(5));

			var outcome = await runner.RunAsync(new SerialProbeRequest(SerialProbeKind.Pos, "x", 9600, null), CancellationToken.None);

			Assert.Equal(SerialProbeResult.Failed, outcome.Result);
		}

		private static byte[] With(byte[] data, int index, byte value)
		{
			var copy = data.ToArray();
			copy[index] = value;
			return copy;
		}

		private static ProcessSerialProbeRunner Sh(string script) => new("/bin/sh", ["-c", script, "sh"], _ => TimeSpan.FromSeconds(10));

		private static void Tty(string sys, string name, string? type)
		{
			string dir = Directory.CreateDirectory(Path.Combine(sys, name)).FullName;
			if (type != null) {
				File.WriteAllText(Path.Combine(dir, "type"), type + "\n");
			}
		}

		private static List<SerialPortInfo> Ports(params string[] paths) => paths.Select(p => new SerialPortInfo(p, p, "uart")).ToList();

		private sealed class FakeRunner(Func<SerialProbeRequest, SerialProbeResult> result, string output = "") : ISerialProbeRunner
		{
			public List<SerialProbeRequest> Requests { get; } = [];

			public IEnumerable<string> Calls => Requests.Select(r => $"{r.Kind} {r.Port} {r.BaudRate}");

			public Task<SerialProbeOutcome> RunAsync(SerialProbeRequest request, CancellationToken cancellationToken)
			{
				Requests.Add(request);
				return Task.FromResult(new SerialProbeOutcome(result(request), output));
			}
		}
	}
}