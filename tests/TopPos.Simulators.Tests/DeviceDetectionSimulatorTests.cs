using System.IO.Ports;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using Flatsoft.Common;
using Microsoft.Extensions.Logging.Abstractions;
using TopPos.DeviceDiscovery;
using TopPos.LockerSimulator;
using TopPos.Platform;
using TopPos.Simulators.Serial;
using Xunit;
using SimulatorScannerConfiguration = TopPos.LockerSimulator.BarcodeScannerConfiguration;

namespace TopPos.Simulators.Tests
{
	/// <summary>
	/// v4: detekcija uređaja (<c>--detect</c>) sa pravim probama kioska nad simulatorima na pty paru: POS i skener se nalaze na
	/// svojim portovima, a ništa što probe pošalju ne otvara vrata — ni simulator kontrolera ni okvir upisne komande u svim
	/// bajtovima koje probe stvarno pošalju na port bez uređaja.
	/// </summary>
	public sealed class DeviceDetectionSimulatorTests : IAsyncLifetime
	{
		// Komande serijskih kontrolera (Serial i SerialDailyExpress, v2 8a42c1d) koje nešto menjaju: otvaranje (AA, BE), restart
		// (FF) i ostale upisne (AB, CC, DE, EE). Čitanje je samo BB i DD.
		private static readonly byte[] __controllerWriteCommands = [0xAA, 0xAB, 0xBE, 0xCC, 0xDE, 0xEE, 0xFF];

		private readonly string _dir = Path.Combine(Path.GetTempPath(), $"toppos-detect-{Guid.NewGuid():N}");
		private LockerEngine? _engine;
		private HttpClient _control = default!;

		public Task InitializeAsync()
		{
			if (!OperatingSystem.IsLinux()) {
				return Task.CompletedTask;
			}
			_engine = new LockerEngine(new LockerSimulatorConfiguration {
				Locker = new LockerConfiguration { ModuleCount = 2, BoxCountPerModule = 8 },
				LockController = new LockControllerConfiguration { Type = "Serial", ComPort = Port(), KioskPortName = Path.Combine(_dir, "ttyLOCK") },
				BarcodeScanner = new SimulatorScannerConfiguration { ComPort = Port(), KioskPortName = Path.Combine(_dir, "ttySCAN") },
				PosTerminal = new PosTerminalSimulatorConfiguration { ComPort = Port(), KioskPortName = Path.Combine(_dir, "ttyPOS") },
				ControlApi = new ControlApiConfiguration { Port = 0 },
			}, NullLogger.Instance);
			_control = new HttpClient { BaseAddress = new Uri($"http://localhost:{_engine.ControlApiPort}/_sim/") };
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			_control?.Dispose();
			if (_engine != null) {
				await _engine.DisposeAsync();
			}
			if (Directory.Exists(_dir)) {
				Directory.Delete(_dir, recursive: true);
			}
		}

		private static ComPortConfiguration Port() => new() { PortName = "", BaudRate = 9600, DataBits = 8, StopBits = StopBits.One, Parity = "None" };

		[LinuxFact]
		[SupportedOSPlatform("linux")]
		public async Task Pos_and_scanner_are_found_and_no_probe_opens_a_door()
		{
			// Port bez uređaja koji snima sve što stigne (kao kontroler koji ne odgovara na tuđe okvire).
			using var silent = new PtySerialPair(Path.Combine(_dir, "ttySILENT"), null);
			using var recorder = new SerialPort(silent.SimulatorPortName, 9600, Parity.None, 8, StopBits.One);
			recorder.Open();
			Assert.True(silent.WaitForSimulator(TimeSpan.FromSeconds(5)));
			var received = new MemoryStream();
			recorder.DataReceived += (_, _) => {
				var buffer = new byte[recorder.BytesToRead];
				int read = recorder.Read(buffer, 0, buffer.Length);
				lock (received) {
					received.Write(buffer, 0, read);
				}
			};

			// Kontroler i nemi port prvi: obe probe prođu i preko njih (strani uređaj za njih).
			var ports = new[] { _engine!.LockControllerPort!, silent.KioskPortName, _engine.BarcodeScannerPort!, _engine.PosTerminalPort! }
							.Select(p => new SerialPortInfo(p, p, "zadat")).ToList();
			var runner = new InProcessSerialProbeRunner(configuration: null, NullLogger.Instance, SerialProbes.Deadline);
			var report = await new DeviceDetector(runner, TextWriter.Null).DetectAsync(ports, null, CancellationToken.None);
			await Task.Delay(300);	// poslednji bajtovi kroz pumpu para

			Assert.Equal(new DetectedDevice(DeviceRole.PosTerminal, "POS", _engine.PosTerminalPort!, 9600, _engine.PosTerminalPort, "zadat"),
						 Assert.Single(report.Devices, d => d.Role == DeviceRole.PosTerminal));
			Assert.Equal(new DetectedDevice(DeviceRole.BarcodeScanner, "BarcodeScanner", _engine.BarcodeScannerPort!, 9600, _engine.BarcodeScannerPort, "zadat"),
						 Assert.Single(report.Devices, d => d.Role == DeviceRole.BarcodeScanner));
			Assert.DoesNotContain(report.Attempts, a => a.Result is SerialProbeResult.TimedOut or SerialProbeResult.Failed);

			Assert.Empty(await _control.GetFromJsonAsync<JsonElement[]>("unlocks") ?? []);

			// Sve što su probe POS-a i skenera (obe brzine) poslale na nemi port: bez okvira upisne komande kontrolera (STX, bajt,
			// komanda, …, ETX na +7), i probe su zaista pisale (ECR okvir počinje sa STX, upit skenera sa „~ SOH“).
			byte[] sent;
			lock (received) {
				sent = received.ToArray();
			}
			Assert.Contains((byte) 0x02, sent);
			Assert.True(sent.AsSpan().IndexOf("~\u0001"u8) >= 0, "upit skenera nije stigao");
			Assert.Null(ControllerWriteFrameAt(sent));
		}

		[Fact]
		public void Write_frame_check_finds_an_open_command_inside_other_bytes()
		{
			Assert.Equal(3, ControllerWriteFrameAt([0x41, 0x42, 0x43, 0x02, 0x05, 0xAA, 0, 0, 0, 0, 0x03, 0x44]));
			Assert.Null(ControllerWriteFrameAt([0x02, 0x01, 0xDD, 0, 0, 0, 0, 0x03]));
			Assert.Null(ControllerWriteFrameAt([0x02, 0x05, 0xAA, 0, 0, 0, 0x03]));	// prekratko za okvir
		}

		/// <summary>Početak prvog 8-bajtnog okvira serijskog kontrolera sa upisnom komandom, ili <c>null</c>.</summary>
		private static int? ControllerWriteFrameAt(byte[] bytes)
		{
			for (int i = 0; i + 7 < bytes.Length; i++) {
				if (bytes[i] == 0x02 && bytes[i + 7] == 0x03 && __controllerWriteCommands.Contains(bytes[i + 2])) {
					return i;
				}
			}
			return null;
		}
	}
}