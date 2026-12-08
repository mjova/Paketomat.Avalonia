using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Flatsoft.Common;
using Microsoft.Extensions.Logging;
using TopPos.Kiosk;
using TopPos.Platform;

namespace TopPos.DeviceDiscovery
{
	/// <summary>
	/// Ulaz režima bez UI-a (<c>Program.Main</c> pre Avalonia-e): <c>--detect</c> (tehničar) i <c>--detect-probe</c> (podproces jedne
	/// probe). Detekcija uzima bravu jedne instance kao kiosk: ne radi dok kiosk drži portove i vezu sa kontrolerom, a kiosk ne
	/// može da se pokrene usred detekcije.
	/// </summary>
	public static class DetectionProgram
	{
		public const int ExitRefused = 2;

		/// <summary>Izlazni kod podprocesa probe: port se ne otvara.</summary>
		public const int ExitPortUnavailable = 3;

		public static int Run(string[] args)
		{
			PlatformServices.AttachToParentConsole();
			try {
				return args[0] switch {
					DetectionCommandLine.Probe => RunProbe(DetectionCommandLine.ParseProbe(args)),
					DetectionCommandLine.Apply => RunApply(DetectionCommandLine.ParseApply(args)),
					_ => RunDetect(DetectionCommandLine.ParseDetect(args)),
				};
			}
			catch (ArgumentException ex) {
				Console.Error.WriteLine(ex.Message);
				Console.Error.WriteLine(DetectionCommandLine.Usage);
				return ExitRefused;
			}
		}

		private static int RunDetect(DetectionOptions options)
		{
			IDisposable? instance;
			try {
				instance = PlatformServices.SingleInstanceGuard.TryAcquire();
			}
			catch (InvalidOperationException ex) {
				Console.Error.WriteLine(ex.Message);
				return ExitRefused;
			}
			if (instance == null) {
				Console.Error.WriteLine("Kiosk (ili druga detekcija) radi i drži uređaje. Zaustaviti ga pa ponoviti (Linux: sudo systemctl stop toppos-kiosk).");
				return ExitRefused;
			}
			using (instance) {
				var paths = PlatformServices.AppPaths;
				string configPath = Path.GetFullPath(options.ConfigPath ?? Path.Combine(paths.ConfigurationDirectory, "app-configuration.json"));
				string? usableConfigPath = null;
				if (File.Exists(configPath)) {
					if (Utility.ReadConfiguration<AppConfiguration>(configPath, out var exception) != null) {
						usableConfigPath = configPath;
					}
					else {
						Console.Error.WriteLine($"Konfiguracija {configPath} nije čitljiva ({exception?.Message}); probe koriste podrazumevana podešavanja.");
					}
				}

				var ports = options.SerialPorts.Count > 0
								? DistinctDevices(options.SerialPorts.Select(port => new SerialPortInfo(port, ResolveDevice(port), "zadat")))
								: PlatformServices.ListSerialPorts();

				var networkScan = new NetworkScan(NetworkRanges.OwnSubnets(), options.Ranges.SelectMany(NetworkRanges.ParseRange).ToList(), options.TcpPort);

				// Tok probe: uz tekstualni izveštaj na standardni izlaz, uz JSON na standardnu grešku (izlaz ostaje čist JSON).
				var progress = options.Json ? Console.Error : Console.Out;
				var networkLog = new StringWriter();
				// Ctrl+C / SIGTERM: nove probe se ne pokreću, a razmena sa BU-om koja je počela se završava (prekid usred odgovora
				// zaključa BU na minute); proces izlazi sa nepotpunim izveštajem.
				using var stop = new CancellationTokenSource();
				using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Cancel(); });
				using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); });
				var detector = new DeviceDetector(ProcessSerialProbeRunner.ForCurrentProcess(), progress, new NetworkProbes(new TextWriterLogger(networkLog)));
				var report = detector.DetectAsync(ports, usableConfigPath, stop.Token, networkScan, options.ControllerType).GetAwaiter().GetResult();

				Console.Out.WriteLine(options.Json ? report.ToJson() : Environment.NewLine + report.ToText());
				string? logFile = WriteLog(paths.LogDirectory, report, networkLog.ToString());
				progress.WriteLine(logFile != null ? $"Log detekcije: {logFile}" : $"Log detekcije nije upisan u {paths.LogDirectory}.");
				if (!options.Write) {
					return report.ExitCode;
				}
				return WriteConfiguration(configPath, report, progress) ? report.ExitCode : ExitRefused;
			}
		}

		/// <summary>
		/// Upis izveštaja detekcije (<c>detect.sh --write</c>: detekcija kao <c>toppos</c>, upis kao root, jer konfiguracija pripada
		/// root-u). Cilj određuje pozivalac (<c>--config</c>, inače folder konfiguracije), nikad izveštaj, koji je napisao proces
		/// korisnika <c>toppos</c>: izveštaj mora da navodi istu konfiguraciju (detekcija ju je pročitala), inače se odbija. Uz
		/// <c>--json</c> izveštaj ide na standardni izlaz, a opis upisa na standardnu grešku. Izlazni kod kao detekcija, a 2 kad upis
		/// nije uspeo.
		/// </summary>
		private static int RunApply(ApplyRequest request)
		{
			DetectionReport report;
			try {
				report = DetectionReport.FromJson(File.ReadAllText(request.ReportPath));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
				Console.Error.WriteLine($"Izveštaj detekcije {request.ReportPath}: {ex.Message}");
				return ExitRefused;
			}
			string configPath = Path.GetFullPath(request.ConfigPath ?? Path.Combine(PlatformServices.AppPaths.ConfigurationDirectory, "app-configuration.json"));
			var output = request.Json ? Console.Error : Console.Out;
			Console.Out.WriteLine(request.Json ? report.ToJson() : Environment.NewLine + report.ToText());
			if (report.ConfigPath == null || Path.GetFullPath(report.ConfigPath) != configPath) {
				Console.Error.WriteLine($"Konfiguracija {configPath} nije menjana: detekcija nije pročitala nju ({report.ConfigPath ?? "nijednu"}).");
				return ExitRefused;
			}
			// Izabran model daje i pozivalac (detect.sh), ne samo izveštaj: izveštaj bez njega bi dozvolio upis Locker.ControllerType.
			if (report.ControllerType != request.ControllerType) {
				Console.Error.WriteLine($"Konfiguracija {configPath} nije menjana: izveštaj je za model kontrolera {report.ControllerType ?? "bilo koji"}, "
										+ $"a izabran je {request.ControllerType ?? "bilo koji"}.");
				return ExitRefused;
			}
			return WriteConfiguration(configPath, report, output) ? report.ExitCode : ExitRefused;
		}

		private static bool WriteConfiguration(string configPath, DetectionReport report, TextWriter output)
		{
			try {
				output.Write(ConfigurationWriter.Apply(configPath, report, DateTime.Now).ToText());
				return true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException) {
				Console.Error.WriteLine($"Konfiguracija {configPath} nije menjana: {ex.Message}");
				return false;
			}
		}

		/// <summary>
		/// Izlazni kod: 0 uređaj odgovara, 1 ne odgovara, 2 proba nije izvršena, 3 port se ne otvara. Dnevnik probe ide na standardnu grešku. Proba radi
		/// samo za detekciju koja drži bravu kioska: odbija se kad brava nije zauzeta (ručno pokretanje), a proces se gasi čim
		/// detekcija nestane (npr. ubijena), da ne bi držao port posle oslobađanja brave.
		/// </summary>
		private static int RunProbe(SerialProbeInvocation invocation)
		{
			var request = invocation.Request;
			var logger = new TextWriterLogger(Console.Error);
			if (!WatchParent(invocation.ParentProcessId)) {
				logger.LogError($"Detekcija (PID {invocation.ParentProcessId}) ne radi; proba se pokreće samo iz --detect.");
				return 2;
			}
			try {
				using var unexpected = PlatformServices.SingleInstanceGuard.TryAcquire();
				if (unexpected != null) {
					logger.LogError("Brava kioska nije zauzeta: proba se pokreće samo iz --detect.");
					return 2;
				}
			}
			catch (InvalidOperationException ex) {
				logger.LogError(ex.Message);
				return 2;
			}
			try {
				AppConfiguration? configuration = null;
				if (request.ConfigPath != null) {
					configuration = Utility.ReadConfiguration<AppConfiguration>(request.ConfigPath, out var exception);
					if (configuration == null) {
						logger.LogWarning($"Konfiguracija {request.ConfigPath} nije čitljiva ({exception?.Message}); podrazumevana podešavanja.");
					}
				}
				ECR.Configuration.logDirectory = Path.Combine(PlatformServices.AppPaths.LogDirectory, "ECR");
				bool found = SerialProbes.RunAsync(request, configuration, logger, CancellationToken.None).GetAwaiter().GetResult();
				return found ? 0 : 1;
			}
			catch (SerialPortUnavailableException ex) {
				logger.LogError(ex.Message);
				return ExitPortUnavailable;
			}
			catch (Exception ex) {
				logger.LogError(ex, $"Proba {request.Kind} na {request.Port} ({request.BaudRate}) nije izvršena.");
				return 2;
			}
		}

		/// <summary><c>false</c> = proces ne postoji. Inače pozadinska nit gasi probu kad proces završi.</summary>
		private static bool WatchParent(int parentProcessId)
		{
			Process parent;
			try {
				parent = Process.GetProcessById(parentProcessId);
			}
			catch (ArgumentException) {
				return false;
			}
			new Thread(() => {
				parent.WaitForExit();
				Environment.Exit(2);
			}) { IsBackground = true, Name = "Detekcija: roditelj" }.Start();
			return true;
		}

		/// <summary>Isti uređaj zadat pod dva imena (npr. by-id i ttyUSB0, COM3 i com3) proba se jednom.</summary>
		private static List<SerialPortInfo> DistinctDevices(IEnumerable<SerialPortInfo> ports)
			=> ports.DistinctBy(port => OperatingSystem.IsWindows() ? port.Device.ToUpperInvariant() : port.Device).ToList();

		private static string ResolveDevice(string port)
		{
			try {
				return File.ResolveLinkTarget(port, returnFinalTarget: true)?.FullName ?? port;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
				return port;
			}
		}

		private static string? WriteLog(string logDirectory, DetectionReport report, string networkLog)
		{
			try {
				Directory.CreateDirectory(logDirectory);
				// PID u imenu: dve detekcije u istoj sekundi (druga odbijena zbog brave) ne dele ime.
				string file = Path.Combine(logDirectory, $"detekcija-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Environment.ProcessId}.log");
				// Uvek nov fajl (ne prati postojeće ime ni link).
				using var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write));
				writer.WriteLine(report.ToText());
				foreach (var attempt in report.Attempts) {
					writer.WriteLine($"--- {attempt.Role} {attempt.Location} {attempt.BaudRate}: {attempt.Result}");
					writer.Write(attempt.Output);
				}
				if (networkLog.Length > 0) {
					writer.WriteLine("--- mreža");
					writer.Write(networkLog);
				}
				writer.WriteLine();
				writer.WriteLine(report.ToJson());
				return file;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Console.Error.WriteLine(ex.Message);
				return null;
			}
		}
	}
}