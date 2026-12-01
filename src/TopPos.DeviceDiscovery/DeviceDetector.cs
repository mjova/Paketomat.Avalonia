using TopPos.Platform;

namespace TopPos.DeviceDiscovery
{
	/// <summary>
	/// Redosled koji je tražio korisnik (1.12.2026): POS terminal, pa barkod skener, pa kontroler. Port na kome je uređaj nađen
	/// se dalje ne proba. Na svakom portu se brzine probaju redom do prve koja odgovori; svi portovi se probaju, da bi se video i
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
			report.Skipped[DeviceRole.LockController] = "detekcija kontrolera još nije urađena";
			return report;
		}

		private async Task FindOnSerialPorts(DeviceRole role, SerialProbeKind kind, string type, List<SerialPortInfo> free, DetectionReport report,
											 CancellationToken cancellationToken)
		{
			progress.WriteLine($"{DetectionReport.RoleName(role)} probam {free.Count} serijskih portova");
			foreach (var port in free.ToList()) {
				foreach (int baudRate in SerialProbes.BaudRates(kind)) {
					var outcome = await runner.RunAsync(new SerialProbeRequest(kind, port.Path, baudRate, report.ConfigPath), cancellationToken);
					report.Attempts.Add(new ProbeAttempt(role, port.Path, baudRate, outcome.Result, outcome.Output));
					progress.WriteLine($"  {port.Path}, {baudRate}: {Describe(outcome.Result)}");
					if (outcome.Result == SerialProbeResult.Found) {
						report.Devices.Add(new DetectedDevice(role, type, port.Path, baudRate, port.Device, port.Kind));
						free.Remove(port);
						break;
					}
					if (outcome.Result == SerialProbeResult.Failed) {
						break;	// port se ne otvara (ne postoji, zauzet, bez prava) — druga brzina ne pomaže
					}
				}
			}
		}

		private static string Describe(SerialProbeResult result) => result switch {
			SerialProbeResult.Found => "NAĐEN",
			SerialProbeResult.NotFound => "ne",
			SerialProbeResult.TimedOut => "nije završila u roku (na portu je drugi uređaj koji šalje podatke?)",
			_ => "port se ne otvara ili proba nije izvršena (detalji u logu)",
		};
	}
}