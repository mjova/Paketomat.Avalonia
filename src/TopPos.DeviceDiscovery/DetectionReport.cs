using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TopPos.Platform;

namespace TopPos.DeviceDiscovery
{
	public enum DeviceRole
	{
		PosTerminal,
		BarcodeScanner,
		LockController,
	}

	public enum DeviceStatus
	{
		Found,
		NotFound,
		/// <summary>Nađen na više mesta; konfiguraciju bira tehničar.</summary>
		Ambiguous,
		/// <summary>Nije traženo (razlog u <see cref="DetectionReport.Skipped"/>).</summary>
		Skipped,
		/// <summary>Nijedna proba nije izvršena (portovi se ne otvaraju, podproces ne radi): odsustvo uređaja nije utvrđeno.</summary>
		ProbeFailed,
	}

	/// <summary>
	/// Nađen uređaj. <paramref name="Type"/> je vrednost za konfiguraciju (<c>Locker.ControllerType</c> za kontroler),
	/// <paramref name="Location"/> port ili adresa.
	/// </summary>
	public sealed record DetectedDevice(DeviceRole Role, string Type, string Location, int? BaudRate, string? Device, string? PortKind);

	/// <summary>Jedna proba; <paramref name="Output"/> (dnevnik probe) ide samo u log.</summary>
	public sealed record ProbeAttempt(DeviceRole Role, string Location, int? BaudRate, SerialProbeResult Result, [property: JsonIgnore] string Output);

	public sealed class DetectionReport
	{
		private static readonly JsonSerializerOptions __json = new() {
			WriteIndented = true,
			Converters = { new JsonStringEnumConverter() },
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,	// ćirilica i ž u porukama čitljivi; izlaz nije HTML
		};

		public static IReadOnlyList<DeviceRole> Roles { get; } = [DeviceRole.PosTerminal, DeviceRole.BarcodeScanner, DeviceRole.LockController];

		public string? ConfigPath { get; init; }

		/// <summary>Model kontrolera koji je izabrao operater (<c>--controller-type</c>); <c>null</c> = traženi svi modeli.</summary>
		public string? ControllerType { get; init; }

		public IReadOnlyList<SerialPortInfo> SerialPorts { get; init; } = [];

		public List<DetectedDevice> Devices { get; } = [];

		public List<ProbeAttempt> Attempts { get; } = [];

		public Dictionary<DeviceRole, string> Skipped { get; } = [];

		/// <summary>Nalazi koji nisu uređaj u konfiguraciji (npr. BU čiji radni port odbija vezu, BU van podmreže).</summary>
		public List<string> Notes { get; } = [];

		/// <summary>Detekcija je prekinuta (Ctrl+C, SIGTERM): izveštaj je nepotpun.</summary>
		public bool Interrupted { get; set; }

		/// <summary>BU je potvrđen (UDP ili web interfejs), ali njegov kontroler nije mogao da se proveri (radni port odbija, ne javlja se, šalje bez prestanka).</summary>
		public bool ControllerUnverified { get; set; }

		/// <summary>Adresu nađenog mrežnog kontrolera javlja više BU modula (različiti MAC): kontroler je dvosmislen, ne upisuje se.</summary>
		public bool ControllerAddressConflict { get; set; }

		public DeviceStatus StatusOf(DeviceRole role)
		{
			if (Skipped.ContainsKey(role)) {
				return DeviceStatus.Skipped;
			}
			var attempts = Attempts.Where(a => a.Role == role).ToList();
			return Devices.Count(d => d.Role == role) switch {
				0 when role == DeviceRole.LockController && ControllerUnverified => DeviceStatus.ProbeFailed,
				1 when role == DeviceRole.LockController && ControllerAddressConflict => DeviceStatus.Ambiguous,
				0 when attempts.Count > 0 && attempts.All(a => a.Result is SerialProbeResult.Failed or SerialProbeResult.PortUnavailable) => DeviceStatus.ProbeFailed,
				0 => DeviceStatus.NotFound,
				1 => DeviceStatus.Found,
				_ => DeviceStatus.Ambiguous,
			};
		}

		/// <summary>
		/// 0 = svaki uređaj nađen tačno jednom; 2 = za neki uređaj nijedna proba nije izvršena; 1 = ostalo (nije nađen, nije
		/// tražen, nađen više puta).
		/// </summary>
		public int ExitCode
			=> Interrupted ? DetectionProgram.ExitRefused
				: Roles.All(role => StatusOf(role) == DeviceStatus.Found) ? 0
				: Roles.Any(role => StatusOf(role) == DeviceStatus.ProbeFailed) ? DetectionProgram.ExitRefused
				: 1;

		public string ToText()
		{
			var text = new StringBuilder();
			text.AppendLine($"Konfiguracija: {ConfigPath ?? "nema (podrazumevana podešavanja poruka POS-a)"}");
			text.AppendLine(SerialPorts.Count == 0
								? "Serijski portovi: nijedan"
								: $"Serijski portovi: {string.Join(", ", SerialPorts.Select(Describe))}");
			if (ControllerType != null) {
				text.AppendLine($"Model kontrolera: {ControllerType} (izabran; Locker.ControllerType se ne menja)");
			}
			foreach (var role in Roles) {
				text.AppendLine($"{RoleName(role),-15}{RoleResult(role)}");
			}
			foreach (string note in Notes) {
				text.AppendLine($"Napomena: {note}");
			}
			if (Interrupted) {
				text.AppendLine("Detekcija je PREKINUTA: izveštaj je nepotpun.");
			}
			return text.ToString();
		}

		public string ToJson()
			=> JsonSerializer.Serialize(new {
				ConfigPath,
				ControllerType,
				SerialPorts,
				Status = Roles.ToDictionary(role => role, StatusOf),
				Devices,
				Skipped,
				Notes,
				Interrupted,
				ControllerUnverified,
				ControllerAddressConflict,
				Attempts,
			}, __json);

		/// <summary>
		/// Izveštaj iz <see cref="ToJson"/> (<c>--detect-apply</c>: upis kao root posle detekcije kao <c>toppos</c>). Dnevnici proba
		/// nisu u JSON-u. Neispravan sadržaj baca <see cref="InvalidOperationException"/>.
		/// </summary>
		public static DetectionReport FromJson(string json)
		{
			JsonData data;
			try {
				data = JsonSerializer.Deserialize<JsonData>(json, __json) ?? throw new InvalidOperationException("Izveštaj detekcije je prazan.");
			}
			catch (JsonException ex) {
				throw new InvalidOperationException($"Izveštaj detekcije nije ispravan JSON: {ex.Message}", ex);
			}
			var report = new DetectionReport {
				ConfigPath = data.ConfigPath,
				ControllerType = data.ControllerType,
				SerialPorts = data.SerialPorts ?? [],
				Interrupted = data.Interrupted,
				ControllerUnverified = data.ControllerUnverified,
				ControllerAddressConflict = data.ControllerAddressConflict,
			};
			report.Devices.AddRange(data.Devices ?? []);
			report.Notes.AddRange(data.Notes ?? []);
			foreach (var (role, reason) in data.Skipped ?? []) {
				report.Skipped[role] = reason;
			}
			report.Attempts.AddRange((data.Attempts ?? []).Select(a => new ProbeAttempt(a.Role, a.Location, a.BaudRate, a.Result, "")));
			return report;
		}

		private sealed record JsonData(string? ConfigPath, string? ControllerType, List<SerialPortInfo>? SerialPorts, List<DetectedDevice>? Devices,
									   Dictionary<DeviceRole, string>? Skipped, List<string>? Notes, bool Interrupted, bool ControllerUnverified,
									   bool ControllerAddressConflict, List<JsonAttempt>? Attempts);

		private sealed record JsonAttempt(DeviceRole Role, string Location, int? BaudRate, SerialProbeResult Result);

		public static string RoleName(DeviceRole role) => role switch {
			DeviceRole.PosTerminal => "POS terminal:",
			DeviceRole.BarcodeScanner => "Barkod skener:",
			DeviceRole.LockController => "Kontroler:",
			_ => role.ToString(),
		};

		private string RoleResult(DeviceRole role)
		{
			var found = Devices.Where(d => d.Role == role).ToList();
			return StatusOf(role) switch {
				DeviceStatus.Found => Describe(found[0]),
				DeviceStatus.Ambiguous => $"nađen na više mesta, proveriti ručno: {string.Join("; ", found.Select(Describe))}",
				DeviceStatus.Skipped => $"nije traženo — {Skipped[role]}",
				DeviceStatus.ProbeFailed => Notes.Count > 0 && role == DeviceRole.LockController
												? "nijedna proba nije izvršena (vidi napomene)"
												: "nijedna proba nije izvršena (portovi se ne otvaraju? detalji u logu)",
				_ => "nije nađen",
			};
		}

		private static string Describe(DetectedDevice device)
		{
			var text = new StringBuilder(device.Location);
			if (device.BaudRate is { } baudRate) {
				text.Append($", {baudRate}");
			}
			if (device.Role == DeviceRole.LockController) {
				text.Append($", {device.Type}");
			}
			if (device.Device != null && device.Device != device.Location) {
				text.Append(device.PortKind == "tcp" ? $" (BU MAC {device.Device})" : $" ({device.Device})");
			}
			return text.ToString();
		}

		private static string Describe(SerialPortInfo port)
			=> port.Device == port.Path ? $"{port.Path} ({port.Kind})" : $"{port.Path} ({port.Kind}, {port.Device})";
	}
}