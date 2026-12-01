using System.IO.Ports;
using Flatsoft.Common;
using Microsoft.Extensions.Logging;
using TopPos.Kiosk;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Port ne postoji, zauzet je ili nema prava; druga brzina ne pomaže.</summary>
	public sealed class SerialPortUnavailableException(string message, Exception innerException) : Exception(message, innerException);

	/// <summary>Vrsta probe serijskog porta; ime je i argument podprocesa.</summary>
	public enum SerialProbeKind
	{
		Pos,
		BarcodeScanner,
	}

	/// <summary>
	/// Probe serijskih uređaja postojećim upitima kioska koji samo čitaju: POS — broj terminala (ReturnTID, <see cref="PosClient.CheckPresence"/>;
	/// nije plaćanje), skener — trajanje „good read“ signala (<see cref="BarcodeScannerClient.CheckPresence"/>). Uvek 8N1 kao u floti.
	/// Izvršava ih podproces (<see cref="ProcessSerialProbeRunner"/>): ECR biblioteka je statička i na stranom uređaju može da ne
	/// izađe.
	/// </summary>
	public static class SerialProbes
	{
		/// <summary>Brzine iz flote, redom kojim se probaju (tasks/todo.md „Činjenice iz koda“).</summary>
		public static IReadOnlyList<int> BaudRates(SerialProbeKind kind) => kind switch {
			SerialProbeKind.Pos => [9600, 115200],
			SerialProbeKind.BarcodeScanner => [9600, 115200],
			_ => throw new ArgumentOutOfRangeException(nameof(kind)),
		};

		/// <summary>
		/// Rok podprocesa. POS: bez uređaja ECR tri puta čeka ACK (3 × 1,5 s); sa terminalom koji potvrdi, odgovor do 15 s, pa
		/// ponavljanje i otkazivanje (3 × 15 s). Skener: jedan upit od 3 s.
		/// </summary>
		public static TimeSpan Deadline(SerialProbeKind kind) => kind switch {
			SerialProbeKind.Pos => TimeSpan.FromSeconds(50),
			SerialProbeKind.BarcodeScanner => TimeSpan.FromSeconds(10),
			_ => throw new ArgumentOutOfRangeException(nameof(kind)),
		};

		public const int PosWaitForAckTimeout = 1500;
		public const int PosFunctionTimeout = 15000;

		/// <summary>
		/// Jedna proba; <c>true</c> = uređaj te vrste odgovara na portu i brzini. <paramref name="configuration"/> (može biti
		/// <c>null</c>) daje samo podešavanja poruka POS-a (valuta, kodna strana), ne port. Port koji ne može da se otvori (ne
		/// postoji, zauzet, bez prava) baca <see cref="SerialPortUnavailableException"/>: klijenti to vraćaju kao „nije prisutan“.
		/// </summary>
		public static async Task<bool> RunAsync(SerialProbeRequest request, AppConfiguration? configuration, ILogger? logger, CancellationToken cancellationToken)
		{
			EnsurePortOpens(request);
			switch (request.Kind) {
				case SerialProbeKind.Pos:
					var posClient = new PosClient(PosConfiguration(request, configuration?.PosTerminal), logger);
					return await posClient.CheckPresence(cancellationToken);
				case SerialProbeKind.BarcodeScanner:
					using (var scannerClient = new BarcodeScannerClient(new BarcodeScannerConfiguration { ComPort = Port(request) }, logger, cancellationToken)) {
						return await scannerClient.CheckPresence(cancellationToken);
					}
				default:
					throw new ArgumentOutOfRangeException(nameof(request));
			}
		}

		internal static PosTerminalConfiguration PosConfiguration(SerialProbeRequest request, PosTerminalConfiguration? configured)
			=> new() {
				TerminalInstalled = true,
				// ECR V3 ključeve samo čuva (ReturnTID ih ne koristi); šablon konfiguracije ih nema.
				ProductKey = configured?.ProductKey ?? new ProductKeyConfiguration { KeyE = "", KeyW = "" },
				ComPort = Port(request),
				IpAddress = "",
				RetryTimeout = 1000,
				WaitForAckTimeout = PosWaitForAckTimeout,
				FunctionTimeout = PosFunctionTimeout,
				Logging = new LoggingConfiguration { Enabled = false },
				ProtocolV1 = configured?.ProtocolV1 ?? new ProtocolV1Configuration(),
				// Valuta ide u poruku kao bajtovi, a proba prolazi i kroz port kontrolera: samo ISO 4217 šifra od tri cifre.
				InputV2 = new InputV2Configuration { AmountCurrency = IsCurrencyCode(configured?.InputV2?.AmountCurrency) ? configured!.InputV2!.AmountCurrency : "941" },
				Encoding = string.IsNullOrWhiteSpace(configured?.Encoding) ? "ISO-8859-5" : configured.Encoding,
			};

		private static bool IsCurrencyCode(string? value) => value is { Length: 3 } && value.All(char.IsAsciiDigit);

		private static void EnsurePortOpens(SerialProbeRequest request)
		{
			try {
				using var port = new SerialPort(request.Port, request.BaudRate, Parity.None, 8, StopBits.One);
				port.Open();
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) {
				throw new SerialPortUnavailableException($"Port {request.Port} se ne otvara: {ex.Message}", ex);
			}
		}

		private static ComPortConfiguration Port(SerialProbeRequest request)
			=> new() { PortName = request.Port, BaudRate = request.BaudRate, DataBits = 8, StopBits = StopBits.One, Parity = nameof(Parity.None) };
	}
}