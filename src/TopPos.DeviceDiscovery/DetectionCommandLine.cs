using TopPos.LockController;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Opcije detekcije (<c>--detect</c>).</summary>
	public sealed class DetectionOptions
	{
		/// <summary>Izveštaj kao JSON na standardnom izlazu (tok probe ide na standardnu grešku).</summary>
		public bool Json { get; init; }

		/// <summary>Nađene uređaje upisati u konfiguraciju (<see cref="ConfigurationWriter"/>).</summary>
		public bool Write { get; init; }

		/// <summary><c>app-configuration.json</c>; bez njega iz foldera konfiguracije platforme.</summary>
		public string? ConfigPath { get; init; }

		/// <summary>Probaju se samo ovi serijski portovi, umesto svih koje platforma nađe.</summary>
		public IReadOnlyList<string> SerialPorts { get; init; } = [];

		/// <summary>Opsezi za mrežni kontroler, uz podmreže mrežnih kartica (<c>192.168.0.0/24</c> ili jedna adresa).</summary>
		public IReadOnlyList<string> Ranges { get; init; } = [];

		/// <summary>Radni port BU modula (kiosk: <c>Locker.TcpController.Port</c>, podrazumevano 4001).</summary>
		public int TcpPort { get; init; } = DetectionCommandLine.DefaultTcpPort;

		/// <summary>
		/// Model kontrolera koji je izabrao operater (<c>Locker.ControllerType</c>; odluka korisnika 3.12.2026: serijski modeli se
		/// probom ne razlikuju pouzdano): proba se samo njegov protokol, a tip se ne upisuje. <c>null</c>: svi tipovi, kao ranije.
		/// </summary>
		public string? ControllerType { get; init; }
	}

	/// <summary>Jedna proba serijskog porta u podprocesu (<c>--detect-probe</c>).</summary>
	public sealed record SerialProbeRequest(SerialProbeKind Kind, string Port, int BaudRate, string? ConfigPath);

	/// <summary>
	/// Upis izveštaja (<c>--detect-apply</c>, kao root): izveštaj, konfiguracija koju određuje pozivalac (ne izveštaj) i oblik
	/// izlaza. <paramref name="ControllerType"/>: model koji je izabrao operater (<c>detect.sh --controller-type</c>) — izveštaj
	/// mora da nosi isti, jer od njega zavisi da li se <c>Locker.ControllerType</c> menja, a izveštaj piše korisnik <c>toppos</c>.
	/// </summary>
	public sealed record ApplyRequest(string ReportPath, string? ConfigPath, bool Json, string? ControllerType = null);

	/// <summary>Poziv podprocesa: proba i PID detekcije koja ga je pokrenula (podproces radi samo dok ona radi).</summary>
	public sealed record SerialProbeInvocation(SerialProbeRequest Request, int ParentProcessId);

	/// <summary>Argumenti komandne linije režima bez UI-a. Neispravan argument baca <see cref="ArgumentException"/> sa porukom za tehničara.</summary>
	public static class DetectionCommandLine
	{
		public const string Detect = "--detect";
		public const string Probe = "--detect-probe";

		/// <summary><c>--detect-apply &lt;izveštaj.json&gt;</c>: upis izveštaja detekcije u konfiguraciju (<c>detect.sh --write</c>, kao root).</summary>
		public const string Apply = "--detect-apply";
		public const int DefaultTcpPort = 4001;

		/// <summary>Modeli kontrolera koje detekcija ume da proba (<c>--controller-type</c>), kako se pišu u <c>Locker.ControllerType</c>.</summary>
		public static IReadOnlyList<string> ControllerTypes { get; } =
			[LockControllerTypes.Serial, LockControllerTypes.SerialDailyExpress, LockControllerTypes.NCU16L, LockControllerTypes.NCU24L];

		public const string Usage =
			"""
			Detekcija uređaja paketomata (kiosk mora biti zaustavljen):
			  TopPos.Kiosk --detect [--json] [--write] [--config <app-configuration.json>] [--serial <port>]... [--range <opseg>]... [--tcp-port <n>]
			                        [--controller-type <tip>]
			    --json             izveštaj kao JSON
			    --write            uređaje nađene tačno jednom upisati u konfiguraciju (pre toga rezervna kopija .bak)
			    --config           konfiguracija (podrazumevano iz foldera konfiguracije)
			    --serial           proba samo zadati port (može više puta); bez njega svi serijski portovi uređaja
			    --range            mrežni kontroler traži i u ovom opsegu (192.168.0.0/24 ili 192.168.0.178; može više puta),
			                       uz podmreže mrežnih kartica
			    --tcp-port         radni port BU modula (podrazumevano 4001)
			    --controller-type  model kontrolera (Serial, SerialDailyExpress, NCU16L, NCU24L): proba se samo on, a
			                       Locker.ControllerType se ne upisuje; bez njega svi modeli
			Izlazni kod: 0 svi uređaji nađeni, 1 neki nije nađen ili je nađen više puta, 2 detekcija (ili sve probe
			nekog uređaja) nije izvršena.
			""";

		public static bool IsDetection(IReadOnlyList<string> args) => args.Count > 0 && (args[0] == Detect || args[0] == Probe || args[0] == Apply);

		/// <summary><c>--detect-apply &lt;izveštaj.json&gt; [--config &lt;app-configuration.json&gt;] [--json] [--controller-type &lt;tip&gt;]</c>.</summary>
		public static ApplyRequest ParseApply(IReadOnlyList<string> args)
		{
			if (args.Count < 2 || args[0] != Apply || args[1].StartsWith("--", StringComparison.Ordinal)) {
				throw new ArgumentException($"Očekivano: {Apply} <izveštaj.json> [--config <app-configuration.json>] [--json] [--controller-type <tip>]");
			}
			string? configPath = null;
			bool json = false;
			string? controllerType = null;
			for (int i = 2; i < args.Count; i++) {
				switch (args[i]) {
					case "--config":
						configPath = Value(args, ref i);
						break;
					case "--json":
						json = true;
						break;
					case "--controller-type":
						controllerType = ControllerType(Value(args, ref i));
						break;
					default:
						throw new ArgumentException($"Nepoznat argument: {args[i]}");
				}
			}
			return new ApplyRequest(args[1], configPath, json, controllerType);
		}

		public static DetectionOptions ParseDetect(IReadOnlyList<string> args)
		{
			if (args.Count == 0 || args[0] != Detect) {
				throw new ArgumentException($"Očekivan {Detect}.");
			}
			bool json = false;
			bool write = false;
			string? configPath = null;
			var serialPorts = new List<string>();
			var ranges = new List<string>();
			int tcpPort = DefaultTcpPort;
			string? controllerType = null;
			for (int i = 1; i < args.Count; i++) {
				switch (args[i]) {
					case "--json":
						json = true;
						break;
					case "--write":
						write = true;
						break;
					case "--config":
						configPath = Value(args, ref i);
						break;
					case "--serial":
						serialPorts.Add(Value(args, ref i));
						break;
					case "--range":
						string range = Value(args, ref i);
						NetworkRanges.ParseRange(range);	// neispravan opseg: poruka odmah, pre svake probe
						ranges.Add(range);
						break;
					case "--tcp-port":
						string port = Value(args, ref i);
						tcpPort = int.TryParse(port, out int parsedPort) && parsedPort is > 0 and < 65536 ? parsedPort : throw new ArgumentException($"Neispravan port: {port}");
						break;
					case "--controller-type":
						controllerType = ControllerType(Value(args, ref i));
						break;
					default:
						throw new ArgumentException($"Nepoznat argument: {args[i]}");
				}
			}
			return new DetectionOptions {
				Json = json, Write = write, ConfigPath = configPath, SerialPorts = serialPorts, Ranges = ranges, TcpPort = tcpPort,
				ControllerType = controllerType,
			};
		}

		private static string ControllerType(string type)
			=> ControllerTypes.Contains(type) ? type : throw new ArgumentException($"Nepoznat model kontrolera: {type} (može: {string.Join(", ", ControllerTypes)})");

		public static SerialProbeInvocation ParseProbe(IReadOnlyList<string> args)
		{
			if (args.Count < 2 || args[0] != Probe) {
				throw new ArgumentException($"Očekivan {Probe} <vrsta>.");
			}
			if (!Enum.TryParse(args[1], ignoreCase: false, out SerialProbeKind kind) || !Enum.IsDefined(kind)) {
				throw new ArgumentException($"Nepoznata vrsta probe: {args[1]}");
			}
			string? port = null;
			int? baudRate = null;
			string? configPath = null;
			int? parent = null;
			for (int i = 2; i < args.Count; i++) {
				switch (args[i]) {
					case "--port":
						port = Value(args, ref i);
						break;
					case "--baud":
						string value = Value(args, ref i);
						baudRate = int.TryParse(value, out int parsed) && parsed > 0 ? parsed : throw new ArgumentException($"Neispravna brzina: {value}");
						break;
					case "--config":
						configPath = Value(args, ref i);
						break;
					case "--parent":
						string pid = Value(args, ref i);
						parent = int.TryParse(pid, out int parsedPid) && parsedPid > 0 ? parsedPid : throw new ArgumentException($"Neispravan PID: {pid}");
						break;
					default:
						throw new ArgumentException($"Nepoznat argument: {args[i]}");
				}
			}
			var request = new SerialProbeRequest(kind, port ?? throw new ArgumentException("Nedostaje --port."),
												 baudRate ?? throw new ArgumentException("Nedostaje --baud."), configPath);
			return new SerialProbeInvocation(request, parent ?? throw new ArgumentException("Nedostaje --parent (proba se pokreće samo iz --detect)."));
		}

		public static IReadOnlyList<string> ProbeArguments(SerialProbeRequest request, int parentProcessId)
		{
			var invariant = System.Globalization.CultureInfo.InvariantCulture;
			var args = new List<string> {
				Probe, request.Kind.ToString(), "--port", request.Port, "--baud", request.BaudRate.ToString(invariant),
				"--parent", parentProcessId.ToString(invariant),
			};
			if (request.ConfigPath != null) {
				args.Add("--config");
				args.Add(request.ConfigPath);
			}
			return args;
		}

		private static string Value(IReadOnlyList<string> args, ref int i)
		{
			if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)) {
				throw new ArgumentException($"{args[i]} traži vrednost.");
			}
			return args[++i];
		}
	}
}