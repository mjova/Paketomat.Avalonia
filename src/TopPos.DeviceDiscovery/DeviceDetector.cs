using System.Net;
using TopPos.LockController;
using TopPos.Platform;

namespace TopPos.DeviceDiscovery
{
	/// <summary>
	/// Redosled koji je tražio korisnik (1.12.2026): POS terminal, pa barkod skener, pa kontroler (prvo serijski portovi). Port
	/// na kome je uređaj nađen se dalje ne proba. Na svakom portu se brzine probaju redom do prve koja odgovori; svi portovi se probaju, da bi se video i
	/// uređaj nađen na više mesta. Prekid (<paramref name="cancellationToken"/>, npr. Ctrl+C) zaustavlja nove probe; izveštaj je
	/// tada nepotpun (<see cref="DetectionReport.Interrupted"/>).
	/// </summary>
	public sealed class DeviceDetector(ISerialProbeRunner runner, TextWriter progress, INetworkProbes? network = null)
	{
		/// <param name="controllerType">
		/// Model koji je izabrao operater (<see cref="DetectionOptions.ControllerType"/>): serijski model se traži samo svojim
		/// protokolom i bez mreže, mrežni samo na mreži. <c>null</c>: oba serijska protokola, pa mreža ako serijski nije nađen.
		/// </param>
		public async Task<DetectionReport> DetectAsync(IReadOnlyList<SerialPortInfo> ports, string? configPath, CancellationToken cancellationToken,
													   NetworkScan? networkScan = null, string? controllerType = null)
		{
			var report = new DetectionReport { ConfigPath = configPath, SerialPorts = ports, ControllerType = controllerType };
			var free = ports.ToList();
			bool networkModel = controllerType is LockControllerTypes.NCU16L or LockControllerTypes.NCU24L;
			try {
				await FindOnSerialPorts(DeviceRole.PosTerminal, SerialProbeKind.Pos, "POS", free, report, cancellationToken);
				await FindOnSerialPorts(DeviceRole.BarcodeScanner, SerialProbeKind.BarcodeScanner, "BarcodeScanner", free, report, cancellationToken);
				if (!networkModel) {
					await FindSerialControllers(free, report, controllerType, cancellationToken);
				}
				if (report.Devices.Any(d => d.Role == DeviceRole.LockController)) {
					progress.WriteLine($"{DetectionReport.RoleName(DeviceRole.LockController)} nađen na serijskom portu; mreža se ne pretražuje");
				}
				else if (controllerType != null && !networkModel) {
					progress.WriteLine($"{DetectionReport.RoleName(DeviceRole.LockController)} {controllerType} je serijski model; mreža se ne pretražuje");
				}
				else if (network == null || networkScan == null) {
					report.Skipped[DeviceRole.LockController] = networkModel ? "mreža nije pretražena" : "na serijskim portovima nije nađen; mreža nije pretražena";
				}
				else {
					await FindNetworkControllers(network, networkScan, report, cancellationToken);
					// Mrežni modeli se razlikuju odgovorom; drugi model na adresi se upisuje (adresa BU-a), uz napomenu.
					foreach (var other in report.Devices.Where(d => d.Role == DeviceRole.LockController && controllerType != null && d.Type != controllerType)) {
						report.Notes.Add($"Na {other.Location} se javlja {other.Type}, a izabran je {controllerType}: proveriti model (Locker.ControllerType se ne menja).");
					}
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				report.Interrupted = true;
				progress.WriteLine("Detekcija prekinuta: nove probe se ne pokreću, izveštaj je nepotpun.");
			}
			return report;
		}

		/// <summary>Najviše adresa na kojima se otvara radni port (svaka do ~10 s); ostale se navode u napomeni.</summary>
		public const int MaxNetworkCandidates = 32;

		/// <summary>
		/// NCU16L/NCU24L iza BU modula, od najnežnijeg (dogovor 1.12.2026): UDP otkrivanje BU-a i web interfejs BU-a (ne diraju
		/// radni port), a radni port na svim adresama samo kad ni jedno ne nađe BU (npr. simulator bez web interfejsa). Na svakoj
		/// kandidat-adresi jedna veza i upit stanja.
		/// </summary>
		private async Task FindNetworkControllers(INetworkProbes probes, NetworkScan scan, DetectionReport report, CancellationToken cancellationToken)
		{
			var hosts = scan.Hosts();
			progress.WriteLine($"{DetectionReport.RoleName(DeviceRole.LockController)} mreža: {hosts.Count} adresa ({scan.Describe()}), radni port {scan.TcpPort}");

			var inScope = hosts.Select(NetworkRanges.ToUInt).ToHashSet();

			// UDP: adresa iz odgovora se aktivno proba samo ako je u pretraženim adresama (podmreže kartica, --range); BU van
			// njih i adresa koju javljaju dva modula su napomena za tehničara.
			var buModules = await probes.DiscoverBuModulesAsync(scan.UdpSubnets, cancellationToken);
			var macByAddress = new Dictionary<uint, string>();
			var conflicted = new HashSet<uint>();
			var buCandidates = new List<IPAddress>();
			foreach (var group in buModules.GroupBy(bu => NetworkRanges.ToUInt(bu.Address))) {
				var address = group.First().Address;
				var macs = group.Select(bu => bu.Mac).Distinct().ToList();
				progress.WriteLine($"  UDP {NetworkProbes.ZNetComDiscoveryPort}: BU {address}, MAC {string.Join(", ", macs)}");
				if (macs.Count > 1) {
					report.Notes.Add($"Adresu {address} javlja više BU modula (MAC {string.Join(", ", macs)}): sukob adresa, podesiti različite adrese ZNetCom alatom.");
					conflicted.Add(group.Key);
				}
				else {
					macByAddress[group.Key] = macs[0];
				}
				if (!inScope.Contains(group.Key)) {
					report.Notes.Add($"BU {address} (MAC {string.Join(", ", macs)}) je van pretraženih adresa ({scan.Describe()}): adresu BU-a podesiti ZNetCom alatom ili ponoviti sa --range.");
					continue;
				}
				buCandidates.Add(address);
			}
			var webInterfaces = await probes.FindZlgWebInterfacesAsync(hosts, cancellationToken);
			foreach (var host in webInterfaces) {
				progress.WriteLine($"  HTTP: web interfejs BU-a (Zlgmcu) na {host}");
			}

			var candidates = buCandidates.Concat(webInterfaces).DistinctBy(NetworkRanges.ToUInt).ToList();
			bool buConfirmed = candidates.Count > 0;
			if (!buConfirmed) {
				progress.WriteLine($"  BU se nije javio ni UDP-om ni preko web interfejsa; proveravam radni port {scan.TcpPort} na svim adresama");
				candidates = (await probes.FindOpenPortAsync(hosts, scan.TcpPort, cancellationToken)).ToList();
			}
			if (candidates.Count > MaxNetworkCandidates) {
				report.Notes.Add($"Radni port se proverava na prvih {MaxNetworkCandidates} od {candidates.Count} adresa; ostale: {string.Join(", ", candidates.Skip(MaxNetworkCandidates))}.");
				candidates = candidates.Take(MaxNetworkCandidates).ToList();
			}

			foreach (var host in candidates) {
				cancellationToken.ThrowIfCancellationRequested();
				string location = $"{host}:{scan.TcpPort}";
				string? mac = macByAddress.GetValueOrDefault(NetworkRanges.ToUInt(host));
				var identity = await probes.IdentifyControllerAsync(host, scan.TcpPort, cancellationToken);
				progress.WriteLine($"  {location}: {Describe(identity)}");
				report.Attempts.Add(new ProbeAttempt(DeviceRole.LockController, location, null, identity switch {
					ControllerIdentity.NCU24L or ControllerIdentity.NCU16L => SerialProbeResult.Found,
					ControllerIdentity.NoAnswer => SerialProbeResult.NotFound,
					_ => SerialProbeResult.PortUnavailable,
				}, ""));
				if (identity is ControllerIdentity.NCU24L or ControllerIdentity.NCU16L) {
					report.Devices.Add(new DetectedDevice(DeviceRole.LockController, identity.ToString(), location, null, mac, "tcp"));
					// Na adresi sa dva BU modula ne zna se koji je odgovorio: dvosmisleno, ne upisuje se.
					report.ControllerAddressConflict |= conflicted.Contains(NetworkRanges.ToUInt(host));
				}
				else if (buConfirmed) {
					report.Notes.Add($"BU {host}{(mac != null ? $" (MAC {mac})" : "")}: {Describe(identity)}.");
					// Potvrđen BU čiji kontroler nije mogao da se proveri: ishod nije „nije nađen“ (izlaz 2).
					report.ControllerUnverified |= identity is not ControllerIdentity.NoAnswer;
				}
			}
		}

		private static string Describe(ControllerIdentity identity) => identity switch {
			ControllerIdentity.NCU24L => "NAĐEN NCU24L",
			ControllerIdentity.NCU16L => "NAĐEN NCU16L",
			ControllerIdentity.NoAnswer => "radni port prima vezu, ali kontroler ne odgovara na upit stanja",
			ControllerIdentity.Refused => "radni port odbija vezu (drži je kiosk ili drugi klijent?)",
			ControllerIdentity.Chatter => "radni port šalje podatke bez prestanka; upit NCU16L nije poslat",
			_ => "radni port se ne javlja",
		};

		/// <summary>
		/// Oba serijska tipa na svakom preostalom portu: protokoli se razlikuju samo bajtovima (v2 8a42c1d), pa uređaj koji
		/// odgovori na oba upita ostaje dvosmislen u izveštaju (bira tehničar). Serial je obično RS232 na ploči (ttyS),
		/// DailyExpress USB adapter (ttyUSB). Sa izabranim modelom (<paramref name="controllerType"/>) samo njegov protokol.
		/// </summary>
		private async Task FindSerialControllers(List<SerialPortInfo> free, DetectionReport report, string? controllerType, CancellationToken cancellationToken)
		{
			SerialProbeKind[] kinds = controllerType switch {
				LockControllerTypes.Serial => [SerialProbeKind.Serial],
				LockControllerTypes.SerialDailyExpress => [SerialProbeKind.SerialDailyExpress],
				_ => [SerialProbeKind.Serial, SerialProbeKind.SerialDailyExpress],
			};
			progress.WriteLine($"{DetectionReport.RoleName(DeviceRole.LockController)} probam {free.Count} serijskih portova ({string.Join(", ", kinds)})");
			foreach (var port in free.ToList()) {
				bool found = false;
				foreach (var kind in kinds) {
					var result = await ProbePort(DeviceRole.LockController, kind, kind.ToString(), port, report, cancellationToken);
					found |= result == SerialProbeResult.Found;
					if (result == SerialProbeResult.PortUnavailable) {
						break;
					}
				}
				if (found) {
					free.Remove(port);
				}
			}
		}

		private async Task FindOnSerialPorts(DeviceRole role, SerialProbeKind kind, string type, List<SerialPortInfo> free, DetectionReport report,
											 CancellationToken cancellationToken)
		{
			progress.WriteLine($"{DetectionReport.RoleName(role)} probam {free.Count} serijskih portova");
			foreach (var port in free.ToList()) {
				if (await ProbePort(role, kind, type, port, report, cancellationToken) == SerialProbeResult.Found) {
					free.Remove(port);
				}
			}
		}

		/// <summary>
		/// Brzine redom do prve koja odgovori; port koji se ne otvara se ne proba dalje, a neuspela proba na jednoj brzini ne
		/// preskače drugu.
		/// </summary>
		private async Task<SerialProbeResult> ProbePort(DeviceRole role, SerialProbeKind kind, string type, SerialPortInfo port, DetectionReport report,
														CancellationToken cancellationToken)
		{
			var last = SerialProbeResult.NotFound;
			foreach (int baudRate in SerialProbes.BaudRates(kind)) {
				var outcome = await runner.RunAsync(new SerialProbeRequest(kind, port.Path, baudRate, report.ConfigPath), cancellationToken);
				report.Attempts.Add(new ProbeAttempt(role, port.Path, baudRate, outcome.Result, outcome.Output));
				progress.WriteLine($"  {port.Path}, {(kind is SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress ? $"{type}, " : "")}{baudRate}: {Describe(outcome.Result)}");
				last = outcome.Result;
				if (outcome.Result == SerialProbeResult.Found) {
					report.Devices.Add(new DetectedDevice(role, type, port.Path, baudRate, port.Device, port.Kind));
					return last;
				}
				if (outcome.Result == SerialProbeResult.PortUnavailable) {
					return last;	// port se ne otvara (ne postoji, zauzet, bez prava) — druga brzina ne pomaže
				}
			}
			return last;
		}

		private static string Describe(SerialProbeResult result) => result switch {
			SerialProbeResult.Found => "NAĐEN",
			SerialProbeResult.NotFound => "ne",
			SerialProbeResult.TimedOut => "nije završila u roku (na portu je drugi uređaj koji šalje podatke?)",
			SerialProbeResult.PortUnavailable => "port se ne otvara (detalji u logu)",
			_ => "proba nije izvršena (detalji u logu)",
		};
	}
}