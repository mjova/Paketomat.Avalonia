using System.Diagnostics;
using System.IO.Ports;
using Flatsoft.Common;
using Microsoft.Extensions.Logging;
using TopPos.Kiosk;
using SerialStatusCommand = TopPos.LockController.Serial.CheckDoorStatusMultipleCommand;
using SerialStatusResponse = TopPos.LockController.Serial.CheckDoorStatusMultipleResponse;
using DailyExpressStatusCommand = TopPos.LockController.SerialDailyExpress.CheckDoorStatusMultipleCommand;
using DailyExpressStatusResponse = TopPos.LockController.SerialDailyExpress.GetAllLocksStatusResponse;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Port ne postoji, zauzet je ili nema prava; druga brzina i druga proba ne pomažu.</summary>
	public sealed class SerialPortUnavailableException(string message, Exception innerException) : Exception(message, innerException);

	/// <summary>
	/// Vrsta probe serijskog porta; ime je i argument podprocesa. Imena kontrolera su vrednosti <c>Locker.ControllerType</c>.
	/// </summary>
	public enum SerialProbeKind
	{
		Pos,
		BarcodeScanner,
		Serial,
		SerialDailyExpress,
	}

	/// <summary>
	/// Probe serijskih uređaja postojećim upitima kioska koji samo čitaju: POS — broj terminala (ReturnTID, <see cref="PosClient.CheckPresence"/>;
	/// nije plaćanje), skener — trajanje „good read“ signala (<see cref="BarcodeScannerClient.CheckPresence"/>), kontroler — stanje
	/// vrata prvog modula (DD; Serial: <c>02 01 DD 00 00 00 00 03</c> → 24 bajta, DailyExpress: <c>02 00 DD FF 00 00 00 03</c> →
	/// 16 bajtova; v2 8a42c1d). Tuđ DD je i za drugi tip čitanje. Uvek 8N1 kao u floti.
	/// Kontroler se ne proba klijentom kioska: proba šalje tačno jedan okvir iz biblioteke protokola, čita odgovor tačne dužine i
	/// proverava ga strože od kioska (komanda DD i adresa u odgovoru; parser kioska prihvata svaku poznatu komandu), a primljeni
	/// bajtovi ne idu u log (port može biti skener koji nije odgovorio, a barkod je pristupni kod).
	/// Izvršava ih podproces (<see cref="ProcessSerialProbeRunner"/>): ECR biblioteka je statička i na stranom uređaju može da ne
	/// izađe.
	/// </summary>
	public static class SerialProbes
	{
		/// <summary>Brzine iz flote, redom kojim se probaju (tasks/todo.md „Činjenice iz koda“).</summary>
		public static IReadOnlyList<int> BaudRates(SerialProbeKind kind) => kind switch {
			SerialProbeKind.Pos => [9600, 115200],
			SerialProbeKind.BarcodeScanner => [9600, 115200],
			SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress => [115200, 9600],
			_ => throw new ArgumentOutOfRangeException(nameof(kind)),
		};

		/// <summary>
		/// Rok podprocesa. POS: bez uređaja ECR tri puta čeka ACK (3 × 1,5 s); sa terminalom koji potvrdi, odgovor do 15 s, pa
		/// ponavljanje i otkazivanje (3 × 15 s). Skener: jedan upit od 3 s. Kontroler: jedan upit od 1,5 s.
		/// </summary>
		public static TimeSpan Deadline(SerialProbeKind kind) => kind switch {
			SerialProbeKind.Pos => TimeSpan.FromSeconds(50),
			SerialProbeKind.BarcodeScanner => TimeSpan.FromSeconds(10),
			SerialProbeKind.Serial or SerialProbeKind.SerialDailyExpress => TimeSpan.FromSeconds(10),
			_ => throw new ArgumentOutOfRangeException(nameof(kind)),
		};

		/// <summary>Rok odgovora kontrolera (kiosk: <c>DoorStatusResponseTimeout</c>, podrazumevano 1 s).</summary>
		public static readonly TimeSpan ControllerResponseTimeout = TimeSpan.FromMilliseconds(1500);

		public const int PosWaitForAckTimeout = 1500;
		public const int PosFunctionTimeout = 15000;

		/// <summary>
		/// Jedna proba; <c>true</c> = uređaj te vrste odgovara na portu i brzini. <paramref name="configuration"/> (može biti
		/// <c>null</c>) daje samo podešavanja poruka POS-a (valuta, kodna strana), ne port. Port koji ne može da se otvori (ne
		/// postoji, zauzet, bez prava; proverava se na 9600, nezavisno od brzine probe) baca
		/// <see cref="SerialPortUnavailableException"/>: klijenti to vraćaju kao „nije prisutan“.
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
				case SerialProbeKind.Serial:
					return await Task.Run(() => QueryController(request, SerialStatusRequest, __serialStatusResponseLength, IsSerialStatusResponse, logger,
																cancellationToken), cancellationToken);
				case SerialProbeKind.SerialDailyExpress:
					return await Task.Run(() => QueryController(request, DailyExpressStatusRequest, __dailyExpressStatusResponseLength,
																IsDailyExpressStatusResponse, logger, cancellationToken), cancellationToken);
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

		/// <summary>Upit stanja prvog modula Serial kontrolera (broj prvih vrata 1).</summary>
		public static byte[] SerialStatusRequest => new SerialStatusCommand(1).Data.ToArray();

		/// <summary>Upit stanja svih brava DailyExpress kontrolera na adresi 0.</summary>
		public static byte[] DailyExpressStatusRequest => new DailyExpressStatusCommand(1).Data.ToArray();

		private const byte __acknowledge = 0x06;
		private const byte __textEnd = 0x03;
		private const byte __statusCommand = 0xDD;
		private const int __serialStatusResponseLength = 24;
		private const int __dailyExpressStatusResponseLength = 16;

		/// <summary>
		/// Odgovor Serial kontrolera na DD prvog modula: dva okvira (ACK, broj, DD, …, ETX) oko 8 statusa, sa istim brojem (1: modul
		/// ili prva vrata) i komandom DD u oba.
		/// </summary>
		internal static bool IsSerialStatusResponse(ReadOnlySpan<byte> data)
			=> data.Length == __serialStatusResponseLength
				&& data[0] == __acknowledge && data[7] == __textEnd && data[16] == __acknowledge && data[23] == __textEnd
				&& data[2] == __statusCommand && data[18] == __statusCommand
				&& data[1] == 1 && data[17] == 1
				&& SerialStatusResponse.TryParse(data) != null;

		/// <summary>Odgovor DailyExpress kontrolera na DD: okvir (ACK, adresa 0, DD, …, ETX) pa 8 statusa.</summary>
		internal static bool IsDailyExpressStatusResponse(ReadOnlySpan<byte> data)
			=> data.Length == __dailyExpressStatusResponseLength
				&& data[0] == __acknowledge && data[7] == __textEnd
				&& data[1] == 0 && data[2] == __statusCommand
				&& DailyExpressStatusResponse.TryParse(data) != null;

		private delegate bool ResponseCheck(ReadOnlySpan<byte> data);

		private static bool QueryController(SerialProbeRequest request, byte[] command, int responseLength, ResponseCheck isResponse, ILogger? logger,
											CancellationToken cancellationToken)
		{
			using var port = new SerialPort(request.Port, request.BaudRate, Parity.None, 8, StopBits.One) { ReadTimeout = 100, WriteTimeout = 1000 };
			port.Open();
			port.DiscardInBuffer();
			port.Write(command, 0, command.Length);
			var response = new byte[responseLength];
			int received = 0;
			var elapsed = Stopwatch.StartNew();
			while (received < responseLength && elapsed.Elapsed < ControllerResponseTimeout) {
				cancellationToken.ThrowIfCancellationRequested();
				try {
					received += port.Read(response, received, responseLength - received);
				}
				catch (TimeoutException) {
				}
			}
			bool valid = received == responseLength && isResponse(response);
			logger?.LogInformation($"Kontroler {request.Kind} na {request.Port} ({request.BaudRate}): primljeno {received} od {responseLength} bajtova, odgovor {(valid ? "ispravan" : "nije ispravan")}.");
			return valid;
		}

		private static bool IsCurrencyCode(string? value) => value is { Length: 3 } && value.All(char.IsAsciiDigit);

		private static void EnsurePortOpens(SerialProbeRequest request)
		{
			try {
				using var port = new SerialPort(request.Port, 9600, Parity.None, 8, StopBits.One);
				port.Open();
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) {
				throw new SerialPortUnavailableException($"Port {request.Port} se ne otvara: {ex.Message}", ex);
			}
		}

		private static ComPortConfiguration Port(SerialProbeRequest request)
			=> new() { PortName = request.Port, BaudRate = request.BaudRate, DataBits = 8, StopBits = StopBits.One, Parity = nameof(Parity.None), RetryCount = 1 };
	}
}