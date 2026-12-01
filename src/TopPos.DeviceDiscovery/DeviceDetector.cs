using TopPos.Platform;

namespace TopPos.DeviceDiscovery
{
	/// <summary>
	/// Redosled koji je tražio korisnik (1.12.2026): POS terminal, pa barkod skener, pa kontroler (prvo serijski portovi). Port
	/// na kome je uređaj nađen se dalje ne proba. Na svakom portu se brzine probaju redom do prve koja odgovori; svi portovi se probaju, da bi se video i
	/// uređaj nađen na više mesta.
	/// </summary>
	public sealed class DeviceDetector(ISerialProbeRunner runner, TextWriter progress)
	{
		public async Task<DetectionReport> DetectAsync(IReadOnlyList<SerialPortInfo> ports, string? configPath, CancellationToken cancellationToken)
		{
			var report = new DetectionReport { ConfigPath = configPath, SerialPorts = ports };
			var free = ports.ToList();
			await FindOnSerialPorts(DeviceRole.PosTerminal, SerialProbeKind.Pos, "POS", free, report, cancellationToken);
			await FindOnSerialPorts(DeviceRole.BarcodeScanner, SerialProbeKind.BarcodeScanner, "BarcodeScanner", free, report, cancellationToken);
			await FindSerialControllers(free, report, cancellationToken);
			if (report.StatusOf(DeviceRole.LockController) == DeviceStatus.NotFound) {
				report.Skipped[DeviceRole.LockController] = "na serijskim portovima nije nađen; mrežni (NCU16L, NCU24L) se još ne traže";
			}
			return report;
		}

		/// <summary>
		/// Oba serijska tipa na svakom preostalom portu: protokoli se razlikuju samo bajtovima (v2 8a42c1d), pa uređaj koji
		/// odgovori na oba upita ostaje dvosmislen u izveštaju (bira tehničar). Serial je obično RS232 na ploči (ttyS),
		/// DailyExpress USB adapter (ttyUSB).
		/// </summary>
		private async Task FindSerialControllers(List<SerialPortInfo> free, DetectionReport report, CancellationToken cancellationToken)
		{
			progress.WriteLine($"{DetectionReport.RoleName(DeviceRole.LockController)} probam {free.Count} serijskih portova (Serial, SerialDailyExpress)");
			foreach (var port in free.ToList()) {
				bool found = false;
				foreach (var kind in (SerialProbeKind[]) [SerialProbeKind.Serial, SerialProbeKind.SerialDailyExpress]) {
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