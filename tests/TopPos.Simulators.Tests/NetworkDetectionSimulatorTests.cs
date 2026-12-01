using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flatsoft.Common;
using Microsoft.Extensions.Logging.Abstractions;
using TopPos.DeviceDiscovery;
using TopPos.LockController;
using TopPos.LockController.NCU24L;
using TopPos.LockerSimulator;
using Xunit;

namespace TopPos.Simulators.Tests
{
	/// <summary>
	/// v4: mrežna detekcija (<c>--detect</c>) nad NCU24L simulatorom koji se ponaša kao BU sa terena (jedna veza, prefiks pred
	/// prvim odgovorom, pauza posle zatvaranja, blokada ako se veza napusti usred odgovora). Simulator nema web interfejs ni UDP
	/// otkrivanje, pa ga nalazi rezervna provera radnog porta.
	/// </summary>
	public sealed class NetworkDetectionSimulatorTests : IAsyncLifetime
	{
		private LockerEngine _engine = default!;
		private HttpClient _control = default!;

		public Task InitializeAsync()
		{
			_engine = new LockerEngine(new LockerSimulatorConfiguration {
				Locker = new LockerConfiguration { ModuleCount = 2, BoxCountPerModule = 24 },
				LockController = new LockControllerConfiguration {
					Type = "NCU24L",
					TcpController = new TcpControllerConfiguration { IpAddress = "127.0.0.1", Port = 0 },
					ListenAddress = "127.0.0.1",
				},
				ControlApi = new ControlApiConfiguration { Port = 0 },
			}, NullLogger.Instance);
			_control = new HttpClient { BaseAddress = new Uri($"http://localhost:{_engine.ControlApiPort}/_sim/") };
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			_control.Dispose();
			await _engine.DisposeAsync();
		}

		[Fact]
		public async Task Ncu24L_behind_a_field_like_bu_is_found_and_left_usable()
		{
			int port = _engine.TcpPort!.Value;
			var scan = new NetworkScan([], [IPAddress.Loopback], port);

			var report = await new DeviceDetector(new NoSerialPorts(), TextWriter.Null, new NetworkProbes(NullLogger.Instance))
									.DetectAsync([], null, CancellationToken.None, scan);

			Assert.Equal(new DetectedDevice(DeviceRole.LockController, "NCU24L", $"127.0.0.1:{port}", null, null, "tcp"), Assert.Single(report.Devices));
			Assert.Empty(await _control.GetFromJsonAsync<JsonElement[]>("unlocks") ?? []);

			// Detekcija nije napustila vezu usred odgovora (BU bi tada odbijao veze 2 min): kiosk posle uobičajene pauze BU-a
			// (novu vezu prima ~1,5 s posle zatvaranja; Linux odbija odmah, Windows ponavlja SYN) radi sa kontrolerom.
			await Task.Delay(TimeSpan.FromSeconds(2.5));
			using var kiosk = new LockControllerClientNCU24L(new TcpControllerConfiguration { IpAddress = "127.0.0.1", Port = port });
			var doors = await kiosk.CheckDoorMultiple(1, TimeSpan.FromSeconds(3), CancellationToken.None);
			Assert.NotNull(doors);
			Assert.All(doors, status => Assert.Equal(DoorStatusCode.Closed, status));
		}

		private sealed class NoSerialPorts : ISerialProbeRunner
		{
			public Task<SerialProbeOutcome> RunAsync(SerialProbeRequest request, CancellationToken cancellationToken)
				=> throw new InvalidOperationException("Nema serijskih portova u ovom testu.");
		}
	}
}