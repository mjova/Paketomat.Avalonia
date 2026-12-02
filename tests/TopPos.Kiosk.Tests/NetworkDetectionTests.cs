using System.Net;
using System.Net.Sockets;
using System.Text;
using Flatsoft.Common;
using TopPos.DeviceDiscovery;
using TopPos.LockController.NCU16L;
using TopPos.LockController.NCU24L;
using TopPos.Platform;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>v4: mrežna detekcija kontrolera (NCU16L/NCU24L iza BU modula) — opsezi, otkrivanje, prepoznavanje, redosled.</summary>
	public sealed class NetworkDetectionTests
	{
		// ---- opsezi ----

		[Theory]
		[InlineData("192.168.0.0/24", 254, "192.168.0.1", "192.168.0.254")]
		[InlineData("192.168.0.178", 1, "192.168.0.178", "192.168.0.178")]
		[InlineData("10.0.0.0/31", 2, "10.0.0.0", "10.0.0.1")]
		[InlineData("192.168.4.0/22", 1022, "192.168.4.1", "192.168.7.254")]
		public void Range_lists_its_hosts(string range, int count, string first, string last)
		{
			var hosts = NetworkRanges.ParseRange(range);

			Assert.Equal(count, hosts.Count);
			Assert.Equal(IPAddress.Parse(first), hosts[0]);
			Assert.Equal(IPAddress.Parse(last), hosts[^1]);
		}

		[Theory]
		[InlineData("192.168.0.0/21")]	// više od 1024 adrese
		[InlineData("192.168.0.0/33")]
		[InlineData("192.168.0")]
		[InlineData("fe80::1")]
		[InlineData("192.168.0.0/24/1")]
		public void Wrong_range_is_rejected(string range)
			=> Assert.Throws<ArgumentException>(() => NetworkRanges.ParseRange(range));

		[Fact]
		public void Own_subnet_larger_than_24_is_scanned_only_around_the_adapter()
		{
			var subnet = new LocalSubnet(IPAddress.Parse("10.1.2.3"), 16);

			var hosts = NetworkRanges.Hosts(subnet).ToList();

			Assert.Equal(253, hosts.Count);	// 10.1.2.1–254 bez kartice
			Assert.DoesNotContain(subnet.Address, hosts);
			Assert.Equal(IPAddress.Parse("10.1.255.255"), subnet.Broadcast);
			Assert.True(subnet.Contains(IPAddress.Parse("10.1.200.7")));
			Assert.False(subnet.Contains(IPAddress.Parse("10.2.0.1")));
		}

		[Fact]
		public void Scan_hosts_join_own_subnets_and_given_ranges_without_own_addresses()
		{
			var scan = new NetworkScan([new LocalSubnet(IPAddress.Parse("192.168.0.10"), 24)],
									   [IPAddress.Parse("192.168.0.20"), IPAddress.Parse("192.168.0.10"), IPAddress.Parse("10.0.0.5")], 4001);

			var hosts = scan.Hosts();

			Assert.Equal(254, hosts.Count);	// 253 iz podmreže + 10.0.0.5; .20 dvaput, kartica .10 nikad
			Assert.DoesNotContain(IPAddress.Parse("192.168.0.10"), hosts);
			Assert.Contains(IPAddress.Parse("10.0.0.5"), hosts);
		}

		[Fact]
		public void Detect_arguments_take_ranges_and_work_port()
		{
			var options = DetectionCommandLine.ParseDetect(["--detect", "--range", "192.168.1.0/24", "--range", "10.0.0.7", "--tcp-port", "14001"]);

			Assert.Equal(["192.168.1.0/24", "10.0.0.7"], options.Ranges);
			Assert.Equal(14001, options.TcpPort);
			Assert.Equal(4001, DetectionCommandLine.ParseDetect(["--detect"]).TcpPort);
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseDetect(["--detect", "--range", "192.168.0.0/16"]));
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseDetect(["--detect", "--tcp-port", "70000"]));
		}

		// ---- okviri ----

		[Fact]
		public void ZNetCom_reply_gives_module_address_and_mac()
		{
			byte[] reply = [0x00, 0x02, 0x00, 0x02, 0x00, 0x14, 0x97, 0x0A, 0x0B, 0x0C, 0xA1, 0xFD, 0, 0, 0, 0, 0, 192, 168, 0, 178, 0x0B, 0xBB, 0x00, 0xFF];

			var module = NetworkProbes.ParseZNetComReply(reply);

			Assert.Equal(new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:0A:0B:0C"), module);
			Assert.Null(NetworkProbes.ParseZNetComReply(reply[..24]));
			Assert.Null(NetworkProbes.ParseZNetComReply(With(reply, 17, 0, 0, 0, 0)));			// 0.0.0.0
			Assert.Null(NetworkProbes.ParseZNetComReply(With(reply, 17, 239, 1, 2, 3)));		// multicast
			Assert.Null(NetworkProbes.ParseZNetComReply(With(reply, 4, 0, 0, 0, 0, 0, 0)));		// MAC 00:00:...
			Assert.Null(NetworkProbes.ParseZNetComReply(With(reply, 11, 0x00)));
		}

		private static byte[] With(byte[] data, int index, params byte[] values)
		{
			var copy = data.ToArray();
			values.CopyTo(copy, index);
			return copy;
		}

		[Fact]
		public async Task Probe_frames_are_the_kiosk_clients_state_requests()
		{
			// Isti bajtovi kao GetState klijenata kiosk-a za modul 1 (njihov BuildCommand je privatan): snimljeni na lažnom serveru.
			Assert.Equal(await FirstBytesSentBy(endpoint => new LockControllerClientNCU24L(endpoint), NetworkProbes.Ncu24LStateRequest.Length), NetworkProbes.Ncu24LStateRequest);
			Assert.Equal(await FirstBytesSentBy(endpoint => new LockControllerClientNCU16L(endpoint), NetworkProbes.Ncu16LStateRequest.Length), NetworkProbes.Ncu16LStateRequest);
		}

		[Fact]
		public void State_responses_are_checked_by_command_and_address()
		{
			Assert.True(NetworkProbes.IsNcu24LStateResponse([0x02, 0x00, 0x00, 0x80, 0x00, 0x03, 0x03, 0x88, 0, 0, 0]));
			Assert.True(NetworkProbes.IsNcu24LStateResponse([0x02, 0x00, 0x00, 0x80, 0x10, 0x03, 0x03, 0x98, 0, 0, 0]));	// ASK uspeh
			Assert.False(NetworkProbes.IsNcu24LStateResponse(NetworkProbes.Ncu24LStateRequest));					// odjek upita (bez podataka)
			Assert.False(NetworkProbes.IsNcu24LStateResponse([0x02, 0x00, 0x00, 0x80, 0x11, 0x03, 0x03, 0x99, 0, 0, 0]));	// ASK greška
			Assert.False(NetworkProbes.IsNcu24LStateResponse([0x02, 0x00, 0x00, 0x81, 0x00, 0x03, 0x03, 0x89, 0, 0, 0]));	// odgovor na otključavanje
			Assert.False(NetworkProbes.IsNcu24LStateResponse([0x02, 0x01, 0x00, 0x80, 0x00, 0x03, 0x03, 0x89, 0, 0, 0]));	// druga adresa
			Assert.True(NetworkProbes.IsNcu16LStateResponse([0x02, 0x00, 0x35, 0, 0, 0, 0, 0x03, 0x3A]));
			Assert.False(NetworkProbes.IsNcu16LStateResponse([0x02, 0x00, 0x36, 0, 0, 0, 0, 0x03, 0x3B]));
			Assert.False(NetworkProbes.IsNcu16LStateResponse([0x02, 0x10, 0x35, 0, 0, 0, 0, 0x03, 0x4A]));
		}

		// ---- prave probe na lažnim serverima ----

		[Fact]
		public async Task Zlg_web_interface_is_recognised_by_its_server_header()
		{
			using var zlg = FakeHttp("microHttp/1.0 Zlgmcu Corporation");
			using var other = FakeHttp("nginx");

			var found = await new NetworkProbes(null, zlg.Port).FindZlgWebInterfacesAsync([IPAddress.Loopback], CancellationToken.None);
			var notFound = await new NetworkProbes(null, other.Port).FindZlgWebInterfacesAsync([IPAddress.Loopback], CancellationToken.None);

			Assert.Equal([IPAddress.Loopback], found);
			Assert.Empty(notFound);
			Assert.StartsWith("GET / HTTP/1.0", zlg.FirstRequest);
		}

		[Fact]
		public async Task Ncu16L_is_identified_after_the_Ncu24L_query_gets_no_answer()
		{
			// NCU16L ćuti na tuđ okvir, a na svoj upit stanja vraća 9 bajtova (35, adresa 0, SUM).
			byte[] answer = [0x02, 0x00, 0x35, 0x00, 0x00, 0x00, 0x00, 0x03, 0x3A];
			using var server = new FakeController(received => received.AsSpan().IndexOf(NetworkProbes.Ncu16LStateRequest) >= 0 ? answer : null);

			var identity = await new NetworkProbes(null).IdentifyControllerAsync(IPAddress.Loopback, server.Port, CancellationToken.None);

			Assert.Equal(ControllerIdentity.NCU16L, identity);
			Assert.Equal([.. NetworkProbes.Ncu24LStateRequest, .. NetworkProbes.Ncu16LStateRequest], server.Received);
		}

		[Fact]
		public async Task Ncu24L_is_identified_by_its_state_answer_and_nothing_else_is_sent()
		{
			byte[] answer = [0x02, 0x00, 0x00, 0x80, 0x00, 0x03, 0x03, 0x88, 0x00, 0x00, 0x00];
			using var server = new FakeController(received => received.AsSpan().IndexOf(NetworkProbes.Ncu24LStateRequest) >= 0 ? answer : null);

			var identity = await new NetworkProbes(null).IdentifyControllerAsync(IPAddress.Loopback, server.Port, CancellationToken.None);

			Assert.Equal(ControllerIdentity.NCU24L, identity);
			Assert.Equal(NetworkProbes.Ncu24LStateRequest, server.Received);
		}

		[Fact]
		public async Task Echo_of_the_query_is_not_an_Ncu24L_but_a_real_answer_after_it_is()
		{
			using (var echo = new FakeController(received => received.TakeLast(Math.Min(received.Length, 8)).ToArray(), answerOnce: false)) {
				Assert.Equal(ControllerIdentity.NoAnswer, await new NetworkProbes(null).IdentifyControllerAsync(IPAddress.Loopback, echo.Port, CancellationToken.None));
			}
			byte[] answer = [0x02, 0x00, 0x00, 0x80, 0x00, 0x03, 0x03, 0x88, 0x00, 0x00, 0x00];
			using (var echoThenAnswer = new FakeController(received => [.. NetworkProbes.Ncu24LStateRequest, .. answer])) {
				Assert.Equal(ControllerIdentity.NCU24L, await new NetworkProbes(null).IdentifyControllerAsync(IPAddress.Loopback, echoThenAnswer.Port, CancellationToken.None));
			}
		}

		[Fact]
		public async Task Work_port_that_never_goes_quiet_gets_no_second_query()
		{
			using var chatter = new FakeController(_ => null, chatterEvery: TimeSpan.FromMilliseconds(50));
			var probes = new NetworkProbes(null, maxQuietWait: TimeSpan.FromSeconds(1), maxQuietWaitBeforeClose: TimeSpan.FromSeconds(1));

			Assert.Equal(ControllerIdentity.Chatter, await probes.IdentifyControllerAsync(IPAddress.Loopback, chatter.Port, CancellationToken.None));
			Assert.Equal(NetworkProbes.Ncu24LStateRequest, chatter.Received);	// NCU16L upit nije poslat
		}

		[Fact]
		public async Task Silent_and_refusing_work_ports_are_reported()
		{
			using (var silent = new FakeController(_ => null)) {
				Assert.Equal(ControllerIdentity.NoAnswer, await new NetworkProbes(null).IdentifyControllerAsync(IPAddress.Loopback, silent.Port, CancellationToken.None));
			}
			int closedPort = FreePort();
			Assert.Equal(ControllerIdentity.Refused, await new NetworkProbes(null).IdentifyControllerAsync(IPAddress.Loopback, closedPort, CancellationToken.None));
		}

		// ---- redosled detekcije ----

		[Fact]
		public async Task Bu_answering_udp_is_identified_without_scanning_the_work_port()
		{
			var network = new FakeNetwork { Bu = [new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:0A:0B:0C")] };
			network.Identities[IPAddress.Parse("192.168.0.178")] = ControllerIdentity.NCU24L;

			var report = await Detect(network);

			Assert.Equal(new DetectedDevice(DeviceRole.LockController, "NCU24L", "192.168.0.178:4001", null, "00:14:97:0A:0B:0C", "tcp"),
						 Assert.Single(report.Devices));
			Assert.False(network.OpenPortScanned);
			Assert.Contains("192.168.0.178:4001, NCU24L (BU MAC 00:14:97:0A:0B:0C)", report.ToText());
		}

		[Fact]
		public async Task Work_port_is_scanned_only_when_no_bu_answers_udp_or_http()
		{
			var network = new FakeNetwork { OpenPorts = [IPAddress.Parse("192.168.0.10")] };
			network.Identities[IPAddress.Parse("192.168.0.10")] = ControllerIdentity.NCU16L;

			var report = await Detect(network);

			Assert.True(network.OpenPortScanned);
			Assert.Equal("NCU16L", Assert.Single(report.Devices).Type);
		}

		[Fact]
		public async Task Bu_whose_work_port_refuses_is_a_note_not_a_device()
		{
			var network = new FakeNetwork { Web = [IPAddress.Parse("192.168.0.178")] };
			network.Identities[IPAddress.Parse("192.168.0.178")] = ControllerIdentity.Refused;

			var report = await Detect(network);

			// Kontroler nije proveren (BU postoji, ali ne prima vezu): izlaz 2, ne „nije nađen“.
			Assert.Equal(DeviceStatus.ProbeFailed, report.StatusOf(DeviceRole.LockController));
			Assert.Equal(DetectionProgram.ExitRefused, report.ExitCode);
			Assert.Contains("vidi napomene", report.ToText());
			Assert.Contains(report.Notes, note => note.Contains("192.168.0.178") && note.Contains("odbija vezu"));
			Assert.False(network.OpenPortScanned);
		}

		[Fact]
		public async Task Serial_ports_that_do_not_open_do_not_skip_the_network()
		{
			var network = new FakeNetwork { Bu = [new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:0A:0B:0C")] };
			network.Identities[IPAddress.Parse("192.168.0.178")] = ControllerIdentity.NCU24L;
			var serial = new FakeSerial(_ => SerialProbeResult.PortUnavailable);

			var report = await new DeviceDetector(serial, TextWriter.Null, network).DetectAsync([new SerialPortInfo("/dev/ttyUSB0", "/dev/ttyUSB0", "usb")], null,
																								  CancellationToken.None, Scan());

			Assert.Equal("NCU24L", Assert.Single(report.Devices).Type);
		}

		[Fact]
		public async Task Refusing_bu_is_unverified_even_after_a_serial_miss()
		{
			var network = new FakeNetwork { Web = [IPAddress.Parse("192.168.0.178")] };
			network.Identities[IPAddress.Parse("192.168.0.178")] = ControllerIdentity.Refused;
			var serial = new FakeSerial(_ => SerialProbeResult.NotFound);

			var report = await new DeviceDetector(serial, TextWriter.Null, network).DetectAsync([new SerialPortInfo("/dev/ttyS0", "/dev/ttyS0", "uart")], null,
																								  CancellationToken.None, Scan());

			Assert.Equal(DeviceStatus.ProbeFailed, report.StatusOf(DeviceRole.LockController));
			Assert.Equal(DetectionProgram.ExitRefused, report.ExitCode);
			Assert.Contains("\"LockController\": \"ProbeFailed\"", report.ToJson());
		}

		[Fact]
		public async Task Bu_outside_the_scanned_addresses_is_only_noted_and_not_queried()
		{
			var network = new FakeNetwork { Bu = [new BuModule(IPAddress.Parse("192.168.1.254"), "00:14:97:01:02:03")] };

			var report = await Detect(network);

			Assert.Contains(report.Notes, note => note.Contains("192.168.1.254") && note.Contains("--range"));
			Assert.DoesNotContain(IPAddress.Parse("192.168.1.254"), network.Identified);
			Assert.True(network.OpenPortScanned);	// BU van opsega nije potvrda: rezervna provera radi
		}

		[Fact]
		public async Task Two_bu_modules_with_one_address_are_a_conflict()
		{
			var network = new FakeNetwork {
				Bu = [new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:00:00:01"), new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:00:00:02")],
			};
			network.Identities[IPAddress.Parse("192.168.0.178")] = ControllerIdentity.NCU24L;

			var report = await Detect(network);

			Assert.Contains(report.Notes, note => note.Contains("sukob adresa"));
			Assert.Null(Assert.Single(report.Devices).Device);	// odgovor se ne pripisuje nijednom MAC-u
			Assert.Equal(DeviceStatus.Ambiguous, report.StatusOf(DeviceRole.LockController));	// i ne upisuje se
		}

		[Fact]
		public async Task At_most_32_work_ports_are_queried()
		{
			var network = new FakeNetwork { OpenPorts = Enumerable.Range(1, 40).Select(i => IPAddress.Parse($"192.168.0.{i + 20}")).ToList() };

			var report = await Detect(network);

			Assert.Equal(DeviceDetector.MaxNetworkCandidates, network.Identified.Count);
			Assert.Contains(report.Notes, note => note.Contains("prvih 32 od 40"));
		}

		[Fact]
		public async Task Interrupted_detection_starts_no_new_probes_and_exits_with_2()
		{
			using var stop = new CancellationTokenSource();
			var network = new FakeNetwork { OpenPorts = [IPAddress.Parse("192.168.0.21"), IPAddress.Parse("192.168.0.22")], OnIdentify = stop.Cancel };

			var report = await new DeviceDetector(new FakeSerial(_ => SerialProbeResult.NotFound), TextWriter.Null, network).DetectAsync([], null, stop.Token, Scan());

			Assert.Single(network.Identified);
			Assert.True(report.Interrupted);
			Assert.Equal(DetectionProgram.ExitRefused, report.ExitCode);
			Assert.Contains("PREKINUTA", report.ToText());
		}

		[Fact]
		public void Link_local_adapter_is_used_only_for_udp_discovery()
		{
			var lan = new LocalSubnet(IPAddress.Parse("192.168.0.10"), 24);
			var linkLocal = new LocalSubnet(IPAddress.Parse("169.254.10.20"), 16);
			var scan = new NetworkScan([lan, linkLocal], [], 4001);

			Assert.Equal([lan, linkLocal], scan.UdpSubnets);
			Assert.Equal([lan], scan.ScannedSubnets);
			Assert.DoesNotContain(scan.Hosts(), host => host.GetAddressBytes()[0] == 169);
		}

		[Fact]
		public async Task Network_is_not_searched_when_a_serial_controller_is_found()
		{
			var network = new FakeNetwork();
			var serial = new FakeSerial(r => r.Kind == SerialProbeKind.Serial ? SerialProbeResult.Found : SerialProbeResult.NotFound);
			var scan = new NetworkScan([new LocalSubnet(IPAddress.Parse("192.168.0.10"), 24)], [], 4001);

			var report = await new DeviceDetector(serial, TextWriter.Null, network).DetectAsync([new SerialPortInfo("/dev/ttyS0", "/dev/ttyS0", "uart")], null,
																								  CancellationToken.None, scan);

			Assert.Equal("Serial", Assert.Single(report.Devices, d => d.Role == DeviceRole.LockController).Type);
			Assert.False(network.Called);
		}

		// ---- izabran model kontrolera (--controller-type, odluka korisnika 3.12.2026) ----

		[Fact]
		public void Controller_type_argument_takes_only_known_models()
		{
			Assert.Equal("SerialDailyExpress", DetectionCommandLine.ParseDetect(["--detect", "--controller-type", "SerialDailyExpress"]).ControllerType);
			Assert.Null(DetectionCommandLine.ParseDetect(["--detect"]).ControllerType);
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseDetect(["--detect", "--controller-type", "Kerong"]));
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseDetect(["--detect", "--controller-type", "serial"]));
			Assert.Throws<ArgumentException>(() => DetectionCommandLine.ParseDetect(["--detect", "--controller-type"]));
		}

		[Fact]
		public async Task Chosen_serial_model_is_probed_only_with_its_protocol_and_without_the_network()
		{
			var network = new FakeNetwork { Bu = [new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:0A:0B:0C")] };
			var requests = new List<SerialProbeRequest>();
			// Uređaj odgovara na oba serijska protokola: bez izbora bi bio dvosmislen.
			var serial = new FakeSerial(r => {
				requests.Add(r);
				return r.Kind is SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress ? SerialProbeResult.Found : SerialProbeResult.NotFound;
			});

			var report = await new DeviceDetector(serial, TextWriter.Null, network).DetectAsync([new SerialPortInfo("/dev/ttyS0", "/dev/ttyS0", "uart")], null,
																								  CancellationToken.None, Scan(), "SerialDailyExpress");

			Assert.Equal("SerialDailyExpress", Assert.Single(report.Devices).Type);
			Assert.Equal(DeviceStatus.Found, report.StatusOf(DeviceRole.LockController));
			Assert.DoesNotContain(requests, r => r.Kind == SerialProbeKind.Serial);
			Assert.False(network.Called);
			Assert.Contains("\"ControllerType\": \"SerialDailyExpress\"", report.ToJson());
			Assert.Equal("SerialDailyExpress", DetectionReport.FromJson(report.ToJson()).ControllerType);
		}

		[Fact]
		public async Task Chosen_serial_model_that_is_not_found_is_not_found_not_skipped()
		{
			var network = new FakeNetwork();

			var report = await new DeviceDetector(new FakeSerial(_ => SerialProbeResult.NotFound), TextWriter.Null, network)
							 .DetectAsync([new SerialPortInfo("/dev/ttyS0", "/dev/ttyS0", "uart")], null, CancellationToken.None, Scan(), "Serial");

			Assert.Equal(DeviceStatus.NotFound, report.StatusOf(DeviceRole.LockController));
			Assert.False(network.Called);
		}

		[Fact]
		public async Task Chosen_network_model_skips_serial_controller_probes()
		{
			var network = new FakeNetwork { Bu = [new BuModule(IPAddress.Parse("192.168.0.178"), "00:14:97:0A:0B:0C")] };
			network.Identities[IPAddress.Parse("192.168.0.178")] = ControllerIdentity.NCU16L;
			var requests = new List<SerialProbeRequest>();
			var serial = new FakeSerial(r => {
				requests.Add(r);
				return SerialProbeResult.Found;	// serijski kontroler bi „odgovorio“, ali se ne proba
			});

			var report = await new DeviceDetector(serial, TextWriter.Null, network).DetectAsync([new SerialPortInfo("/dev/ttyS0", "/dev/ttyS0", "uart"),
																								  new SerialPortInfo("/dev/ttyS1", "/dev/ttyS1", "uart"),
																								  new SerialPortInfo("/dev/ttyS2", "/dev/ttyS2", "uart")],
																								 null, CancellationToken.None, Scan(), "NCU24L");

			Assert.DoesNotContain(requests, r => r.Kind is SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress);
			Assert.Equal("NCU16L", Assert.Single(report.Devices, d => d.Role == DeviceRole.LockController).Type);
			Assert.Contains(report.Notes, note => note.Contains("javlja NCU16L, a izabran je NCU24L"));
		}

		private static NetworkScan Scan() => new([new LocalSubnet(IPAddress.Parse("192.168.0.10"), 24)], [], 4001);

		private static Task<DetectionReport> Detect(FakeNetwork network)
			=> new DeviceDetector(new FakeSerial(_ => SerialProbeResult.NotFound), TextWriter.Null, network).DetectAsync([], null, CancellationToken.None, Scan());

		private static async Task<byte[]> FirstBytesSentBy(Func<TcpControllerConfiguration, IDisposable> createClient, int count)
		{
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			try {
				int port = ((IPEndPoint) listener.LocalEndpoint).Port;
				var accept = listener.AcceptTcpClientAsync();
				using var client = createClient(new TcpControllerConfiguration { IpAddress = "127.0.0.1", Port = port });
				var check = ((TopPos.LockController.ILockControllerClient) client).CheckDoorMultiple(1, TimeSpan.FromMilliseconds(300), CancellationToken.None).AsTask();
				using var accepted = await accept.WaitAsync(TimeSpan.FromSeconds(10));
				var stream = accepted.GetStream();
				var bytes = new byte[count];
				int read = 0;
				while (read < count) {
					read += await stream.ReadAsync(bytes.AsMemory(read)).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
				}
				accepted.Close();
				await check.WaitAsync(TimeSpan.FromSeconds(20));
				return bytes;
			}
			finally {
				listener.Stop();
			}
		}

		private static int FreePort()
		{
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			int port = ((IPEndPoint) listener.LocalEndpoint).Port;
			listener.Stop();
			return port;
		}

		private static FakeHttpServer FakeHttp(string server) => new(server);

		private sealed class FakeHttpServer : IDisposable
		{
			private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
			private readonly Task _serve;

			public FakeHttpServer(string server)
			{
				_listener.Start();
				_serve = Task.Run(async () => {
					try {
						using var client = await _listener.AcceptTcpClientAsync();
						var stream = client.GetStream();
						var buffer = new byte[1024];
						int count = await stream.ReadAsync(buffer);
						FirstRequest = Encoding.ASCII.GetString(buffer, 0, count);
						await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.0 200 OK\r\nServer: {server}\r\nContent-Type: text/html\r\n\r\n<html></html>"));
					}
					catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) {
					}
				});
			}

			public int Port => ((IPEndPoint) _listener.LocalEndpoint).Port;

			public string FirstRequest { get; private set; } = "";

			public void Dispose()
			{
				_listener.Stop();
				_serve.Wait(TimeSpan.FromSeconds(5));
			}
		}

		/// <summary>Jedna veza; posle svakog primljenog dela pita <paramref name="answer"/> šta da vrati (null = ćuti).</summary>
		private sealed class FakeController : IDisposable
		{
			private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
			private readonly List<byte> _received = [];
			private readonly Task _serve;

			/// <param name="answerOnce">Posle prvog odgovora ćuti (inače odgovara na svaki primljeni deo).</param>
			/// <param name="chatterEvery">Šalje bajt 0x55 u ovom ritmu, bez prestanka (uređaj koji nikad ne utihne).</param>
			public FakeController(Func<byte[], byte[]?> answer, bool answerOnce = true, TimeSpan? chatterEvery = null)
			{
				_listener.Start();
				_serve = Task.Run(async () => {
					try {
						using var client = await _listener.AcceptTcpClientAsync();
						var stream = client.GetStream();
						using var stop = new CancellationTokenSource();
						var chatter = chatterEvery is { } interval
										? Task.Run(async () => {
											try {
												while (!stop.IsCancellationRequested) {
													await stream.WriteAsync(new byte[] { 0x55 }, stop.Token);
													await Task.Delay(interval, stop.Token);
												}
											}
											catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) {
											}
										})
										: Task.CompletedTask;
						var buffer = new byte[256];
						int count;
						while ((count = await stream.ReadAsync(buffer)) > 0) {
							byte[] pending;
							lock (_received) {
								_received.AddRange(buffer.Take(count));
								pending = buffer.Take(count).ToArray();
							}
							byte[] all;
							lock (_received) {
								all = _received.ToArray();
							}
							if (answer(answerOnce ? all : pending) is { } reply) {
								await stream.WriteAsync(reply);
								if (answerOnce) {
									answer = _ => null;
								}
							}
						}
						stop.Cancel();
						await chatter;
					}
					catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) {
					}
				});
			}

			public int Port => ((IPEndPoint) _listener.LocalEndpoint).Port;

			public byte[] Received
			{
				get {
					lock (_received) {
						return _received.ToArray();
					}
				}
			}

			public void Dispose()
			{
				_listener.Stop();
				_serve.Wait(TimeSpan.FromSeconds(5));
			}
		}

		private sealed class FakeNetwork : INetworkProbes
		{
			public IReadOnlyList<BuModule> Bu { get; init; } = [];
			public IReadOnlyList<IPAddress> Web { get; init; } = [];
			public IReadOnlyList<IPAddress> OpenPorts { get; init; } = [];
			public Dictionary<IPAddress, ControllerIdentity> Identities { get; } = [];
			public bool OpenPortScanned { get; private set; }
			public bool Called { get; private set; }
			public List<IPAddress> Identified { get; } = [];
			public Action? OnIdentify { get; init; }

			public Task<IReadOnlyList<BuModule>> DiscoverBuModulesAsync(IReadOnlyList<LocalSubnet> subnets, CancellationToken cancellationToken)
			{
				Called = true;
				return Task.FromResult(Bu);
			}

			public Task<IReadOnlyList<IPAddress>> FindZlgWebInterfacesAsync(IReadOnlyList<IPAddress> hosts, CancellationToken cancellationToken)
			{
				Called = true;
				return Task.FromResult(Web);
			}

			public Task<IReadOnlyList<IPAddress>> FindOpenPortAsync(IReadOnlyList<IPAddress> hosts, int port, CancellationToken cancellationToken)
			{
				OpenPortScanned = true;
				return Task.FromResult(OpenPorts);
			}

			public Task<ControllerIdentity> IdentifyControllerAsync(IPAddress host, int port, CancellationToken cancellationToken)
			{
				Identified.Add(host);
				OnIdentify?.Invoke();
				return Task.FromResult(Identities.GetValueOrDefault(host, ControllerIdentity.NoAnswer));
			}
		}

		private sealed class FakeSerial(Func<SerialProbeRequest, SerialProbeResult> result) : ISerialProbeRunner
		{
			public Task<SerialProbeOutcome> RunAsync(SerialProbeRequest request, CancellationToken cancellationToken)
				=> Task.FromResult(new SerialProbeOutcome(result(request), ""));
		}
	}
}