using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TopPos.Kiosk;
using TopPos.LockController;
using TopPos.Platform;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Jedna izmena konfiguracije: putanja svojstva, stara (<c>null</c> = nije postojala) i nova vrednost.</summary>
	public sealed record ConfigurationChange(string Path, string? Old, string New);

	public sealed class ConfigurationUpdate
	{
		public List<ConfigurationChange> Changes { get; } = [];

		/// <summary>Uređaji koji se ne upisuju (nisu nađeni, nađeni više puta, nisu provereni, isti port kao druga uloga) i upozorenja.</summary>
		public List<string> Notes { get; } = [];

		/// <summary>Kopija konfiguracije pre upisa; <c>null</c> kad izmena nema.</summary>
		public string? BackupPath { get; set; }

		public string ToText()
		{
			var text = new StringBuilder();
			if (Changes.Count == 0) {
				text.AppendLine("Konfiguracija: bez izmena.");
			}
			else {
				text.AppendLine($"Konfiguracija: upisano ({Changes.Count}), prethodna je u {BackupPath}");
				foreach (var change in Changes) {
					text.AppendLine($"  {change.Path}: {change.Old ?? "(nije postojalo)"} → {change.New}");
				}
			}
			foreach (string note in Notes) {
				text.AppendLine($"  {note}");
			}
			return text.ToString();
		}
	}

	/// <summary>
	/// Upis nađenih uređaja u <c>app-configuration.json</c> (<c>--write</c>, odluka korisnika 1.12.2026): samo uređaj nađen tačno
	/// jednom, samo svojstva porta, brzine, tipa i adrese kontrolera; ostatak fajla (redosled, ostala svojstva) ostaje.
	/// Vrednosti iz izveštaja se proveravaju pre bilo kakve izmene (izveštaj na Linuxu piše proces korisnika <c>toppos</c>, a
	/// upisuje root). Pre upisa rezervna kopija; upis je atomska zamena sa istim vlasnikom i pravima
	/// (<see cref="PlatformServices.ReplaceFileAtomically"/>); novi sadržaj se pre upisa čita kao kiosk. Prekinuta detekcija,
	/// nepostojeća konfiguracija, simbolička veza i neispravna vrednost se odbijaju (<see cref="InvalidOperationException"/>).
	/// </summary>
	public static class ConfigurationWriter
	{
		private static readonly JsonSerializerOptions __write = new() {
			WriteIndented = true,
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,	// ćirilica i ž u konfiguraciji ostaju čitljivi
		};

		/// <summary>Brzine koje detekcija proba (<see cref="SerialProbes.BaudRates"/>) — druge vrednosti nisu iz detekcije.</summary>
		private static readonly int[] __baudRates = [9600, 115200];

		public static ConfigurationUpdate Apply(string configPath, DetectionReport report, DateTime now)
		{
			if (report.Interrupted) {
				throw new InvalidOperationException("Detekcija je prekinuta: konfiguracija se ne menja.");
			}
			if (report.ControllerType != null && !DetectionCommandLine.ControllerTypes.Contains(report.ControllerType)) {
				throw new InvalidOperationException($"Neispravan model kontrolera u izveštaju ({report.ControllerType}): konfiguracija se ne menja.");
			}
			if (!File.Exists(configPath)) {
				throw new InvalidOperationException($"Nema {configPath}: --write menja postojeću konfiguraciju (šablon sa instalacije ili sa portala).");
			}
			if (new FileInfo(configPath).LinkTarget != null) {
				throw new InvalidOperationException($"{configPath} je simbolička veza: ne menja se.");
			}
			var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject
						?? throw new InvalidOperationException($"{configPath} nije JSON objekat.");

			var update = new ConfigurationUpdate();
			var found = new Dictionary<DeviceRole, DetectedDevice>();
			foreach (var role in DetectionReport.Roles) {
				var status = report.StatusOf(role);
				if (status != DeviceStatus.Found) {
					update.Notes.Add($"{DetectionReport.RoleName(role)} ne upisuje se ({Describe(status)}).");
					continue;
				}
				var device = report.Devices.Single(d => d.Role == role);
				Validate(device, report.ControllerType);
				found[role] = device;
			}
			SkipPortCollisions(root, found, update, keepsControllerType: report.ControllerType != null);

			foreach (var (role, device) in found) {
				switch (role) {
					case DeviceRole.PosTerminal:
						var pos = Child(root, "PosTerminal");
						SetPort(update, Child(pos, "ComPort"), "PosTerminal.ComPort", device);
						if (!IsTrue(pos["TerminalInstalled"])) {
							update.Notes.Add("POS terminal: PosTerminal.TerminalInstalled nije true — kiosk ga ne koristi dok se ne uključi (ne menja se).");
						}
						break;
					case DeviceRole.BarcodeScanner:
						SetPort(update, Child(Child(root, "BarcodeScanner"), "ComPort"), "BarcodeScanner.ComPort", device);
						break;
					case DeviceRole.LockController:
						var locker = Child(root, "Locker");
						// Izabran model (--controller-type) postavlja operater; detekcija upisuje samo port ili adresu.
						string controllerType = report.ControllerType ?? device.Type;
						if (report.ControllerType == null) {
							Set(update, locker, "Locker", "ControllerType", device.Type);
						}
						else if (Text(locker["ControllerType"]) != report.ControllerType) {
							update.Notes.Add($"Upozorenje: Locker.ControllerType je {Text(locker["ControllerType"]) ?? "prazan"}, a detekcija je tražila {report.ControllerType} (ne menja se).");
						}
						if (IsNetworkController(device.Type)) {
							var (address, port) = SplitEndpoint(device.Location);
							var tcp = Child(locker, "TcpController");
							Set(update, tcp, "Locker.TcpController", "IpAddress", address);
							Set(update, tcp, "Locker.TcpController", "Port", port);
						}
						else {
							SetPort(update, Child(locker, "ComPort"), "Locker.ComPort", device);
						}
						int boxCount = locker["LockerBoxCount"] is JsonValue count && count.TryGetValue(out int parsedCount) ? parsedCount : 0;
						if (LockControllerTypes.ValidateDoorCount(controllerType, boxCount) is { } doorCountError) {
							update.Notes.Add($"Upozorenje: Locker.LockerBoxCount ({boxCount}) i tip {controllerType}: {doorCountError}");
						}
						break;
				}
			}
			if (update.Changes.Count == 0) {
				return update;
			}

			string json = root.ToJsonString(__write);
			// Kiosk mora da pročita novi sadržaj (isti čitač kao pri pokretanju).
			_ = JsonSerializer.Deserialize<AppConfiguration>(json) ?? throw new InvalidOperationException("Nova konfiguracija nije čitljiva.");

			string backup = $"{configPath}.{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.bak";
			File.Copy(configPath, backup, overwrite: false);	// kopira i prava pristupa
			PlatformServices.ReplaceFileAtomically(configPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json + Environment.NewLine));
			update.BackupPath = backup;
			return update;
		}

		/// <summary>
		/// Vrednosti iz izveštaja pre upisa: tip odgovara ulozi i prenosu, serijski port je ime bez kontrolnih znakova, brzina je
		/// jedna od onih koje detekcija proba, mrežni kontroler ima IPv4 adresu i port 1–65535. Uz izabran model kontrolera
		/// (<paramref name="controllerType"/>) serijski kontroler mora biti tog modela, a mrežni mrežni.
		/// </summary>
		private static void Validate(DetectedDevice device, string? controllerType)
		{
			string? error = device.Role switch {
				DeviceRole.LockController when controllerType != null
											   && (IsNetworkController(controllerType) ? !IsNetworkController(device.Type) : device.Type != controllerType)
					=> $"tip kontrolera {device.Type}, izabran {controllerType}",
				DeviceRole.PosTerminal when device.Type != "POS" => $"tip {device.Type}",
				DeviceRole.BarcodeScanner when device.Type != "BarcodeScanner" => $"tip {device.Type}",
				DeviceRole.LockController when !IsNetworkController(device.Type) && device.Type is not (LockControllerTypes.Serial or LockControllerTypes.SerialDailyExpress)
					=> $"tip kontrolera {device.Type}",
				_ => null,
			};
			if (error == null && device.Role == DeviceRole.LockController && IsNetworkController(device.Type)) {
				error = TrySplitEndpoint(device.Location, out _, out _) ? null : $"adresa {device.Location}";
			}
			else if (error == null) {
				error = !IsSerialPortName(device.Location) ? $"port {device.Location}"
						: device.BaudRate is not { } baudRate || !__baudRates.Contains(baudRate) ? $"brzina {device.BaudRate}"
						: null;
			}
			if (error != null) {
				throw new InvalidOperationException($"{DetectionReport.RoleName(device.Role)} neispravna vrednost u izveštaju ({error}): konfiguracija se ne menja.");
			}
		}

		/// <summary>
		/// Nađen uređaj ne sme da dobije port koji posle upisa ima i druga uloga (zadržana vrednost iz konfiguracije: skener se
		/// pri pokretanju otvara pre POS-a i zauzeo bi ga). Poređenje po stvarnom uređaju (by-id link i ttyUSB0 su isti port).
		/// </summary>
		private static void SkipPortCollisions(JsonObject root, Dictionary<DeviceRole, DetectedDevice> found, ConfigurationUpdate update, bool keepsControllerType)
		{
			var ports = new Dictionary<DeviceRole, string>();
			var kept = new HashSet<DeviceRole>();	// port ostaje iz konfiguracije: sam se ne upisuje, ali ga drugi ne smeju dobiti
			// Port kontrolera po konfiguraciji posle upisa: uz izabran model (--controller-type) tip se ne upisuje, pa važi tip iz
			// konfiguracije — serijski tip zadržava i svoj port kad je nađen mrežni kontroler.
			string? configuredType = Text(root["Locker"]?["ControllerType"]);
			bool configuredSerial = configuredType is LockControllerTypes.Serial or LockControllerTypes.SerialDailyExpress;
			foreach (var role in DetectionReport.Roles) {
				if (found.TryGetValue(role, out var device)) {
					bool networkDevice = role == DeviceRole.LockController && IsNetworkController(device.Type);
					bool serialAfterWrite = role != DeviceRole.LockController || (keepsControllerType ? configuredSerial : !networkDevice);
					string? port = networkDevice ? Text(root["Locker"]?["ComPort"]?["PortName"]) : device.Device ?? device.Location;
					if (serialAfterWrite && !string.IsNullOrWhiteSpace(port)) {
						ports[role] = port;
						if (networkDevice) {
							kept.Add(role);
						}
					}
					continue;
				}
				string? configured = role switch {
					DeviceRole.PosTerminal when IsTrue(root["PosTerminal"]?["TerminalInstalled"]) => Text(root["PosTerminal"]?["ComPort"]?["PortName"]),
					DeviceRole.BarcodeScanner => Text(root["BarcodeScanner"]?["ComPort"]?["PortName"]),
					DeviceRole.LockController when Text(root["Locker"]?["ControllerType"]) is LockControllerTypes.Serial or LockControllerTypes.SerialDailyExpress
						=> Text(root["Locker"]?["ComPort"]?["PortName"]),
					_ => null,
				};
				if (!string.IsNullOrWhiteSpace(configured)) {
					ports[role] = configured;
				}
			}
			foreach (var role in found.Keys.ToList()) {
				if (kept.Contains(role) || !ports.TryGetValue(role, out string? port)) {
					continue;
				}
				var other = ports.FirstOrDefault(p => p.Key != role && SameDevice(p.Value, port));
				if (other.Value != null) {
					update.Notes.Add($"{DetectionReport.RoleName(role)} ne upisuje se: {found[role].Location} je u konfiguraciji port uloge "
									 + $"„{DetectionReport.RoleName(other.Key).TrimEnd(':')}“ — proveriti ručno.");
					found.Remove(role);
				}
			}
		}

		private static bool SameDevice(string a, string b) => string.Equals(Resolve(a), Resolve(b), StringComparison.Ordinal);

		private static string Resolve(string port)
		{
			try {
				return File.ResolveLinkTarget(port, returnFinalTarget: true)?.FullName ?? port;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
				return port;
			}
		}

		private static bool IsNetworkController(string type) => type is LockControllerTypes.NCU16L or LockControllerTypes.NCU24L;

		private static bool IsSerialPortName(string name)
			=> !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && !name.Any(char.IsControl);

		private static bool TrySplitEndpoint(string location, out string address, out int port)
		{
			address = "";
			port = 0;
			int colon = location.LastIndexOf(':');
			if (colon <= 0 || !int.TryParse(location[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535) {
				return false;
			}
			address = location[..colon];
			return address.Split('.').Length == 4 && IPAddress.TryParse(address, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork;
		}

		private static (string Address, int Port) SplitEndpoint(string location)
			=> TrySplitEndpoint(location, out string address, out int port) ? (address, port) : throw new InvalidOperationException($"Neispravna adresa {location}.");

		private static bool IsTrue(JsonNode? node) => node is JsonValue value && value.TryGetValue(out bool flag) && flag;

		private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

		private static string Describe(DeviceStatus status) => status switch {
			DeviceStatus.NotFound => "nije nađen",
			DeviceStatus.Ambiguous => "nađen na više mesta",
			DeviceStatus.Skipped => "nije traženo",
			_ => "nije proveren",
		};

		private static JsonObject Child(JsonObject parent, string name)
		{
			if (parent[name] is JsonObject child) {
				return child;
			}
			if (parent[name] != null) {
				throw new InvalidOperationException($"Svojstvo {name} u konfiguraciji nije objekat.");
			}
			child = [];
			parent[name] = child;
			return child;
		}

		/// <summary>Port i brzina; parametri koji nedostaju (i posle mrežnog kontrolera) dobijaju 8N1 kao uspešna proba.</summary>
		private static void SetPort(ConfigurationUpdate update, JsonObject comPort, string path, DetectedDevice device)
		{
			Set(update, comPort, path, "PortName", device.Location);
			Set(update, comPort, path, "BaudRate", device.BaudRate!.Value);
			if (comPort["DataBits"] is not JsonValue dataBits || !dataBits.TryGetValue(out int bits) || bits == 0) {
				Set(update, comPort, path, "DataBits", 8);
			}
			if (comPort["StopBits"] is null) {
				Set(update, comPort, path, "StopBits", 1);
			}
			if (string.IsNullOrWhiteSpace(Text(comPort["Parity"]))) {
				Set(update, comPort, path, "Parity", "None");
			}
		}

		private static void Set(ConfigurationUpdate update, JsonObject parent, string path, string name, string value)
		{
			string? old = parent[name]?.ToString();
			if (Text(parent[name]) != value) {
				parent[name] = value;
				update.Changes.Add(new ConfigurationChange($"{path}.{name}", old, value));
			}
		}

		private static void Set(ConfigurationUpdate update, JsonObject parent, string path, string name, int value)
		{
			string? old = parent[name]?.ToString();
			if (parent[name] is not JsonValue current || !current.TryGetValue(out int existing) || existing != value) {
				parent[name] = value;
				update.Changes.Add(new ConfigurationChange($"{path}.{name}", old, value.ToString(CultureInfo.InvariantCulture)));
			}
		}
	}
}