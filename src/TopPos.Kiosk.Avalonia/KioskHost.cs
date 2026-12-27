using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Flatsoft.Common;
using Flatsoft.Common.UI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Compact;
using TopPos.Kiosk.AgentCommunication;
using TopPos.Kiosk.Logging;
using TopPos.Kiosk.UI.Views;
using TopPos.Kiosk.ViewModels;
using TopPos.Kiosk.Workflow;
using TopPos.LockController;
using TopPos.LockController.NCU16L;
using TopPos.LockController.NCU24L;
using TopPos.LockController.SerialDailyExpress;
using TopPos.PenPosService;
using TopPos.Platform;
using TopPos.Service;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace TopPos.Kiosk.UI
{
	/// <summary>
	/// Kompozicija i životni ciklus kioska — v2 <c>App.OnStartup</c>, <c>OnSessionEnding</c>/<c>OnExit</c> i <c>CompleteShutdown</c>,
	/// istim redosledom. Razlike: putanje iz <see cref="IAppPaths"/>, provere uređaja van UI niti (v2: <c>.Result</c> na UI niti,
	/// prozor tek posle njih), kraj procesa i sa SIGTERM-a (<see cref="ShutdownSignal"/>), kanal ka Agentu preko transporta
	/// platforme (named pipe ili Unix socket).
	/// </summary>
	internal sealed class KioskHost(IClassicDesktopStyleApplicationLifetime lifetime, MainWindow window)
	{
		private readonly IAppPaths _paths = PlatformServices.AppPaths;

		private ILogger? _logger;
		private IDisposable? _singleInstance;
		private ShutdownSignal? _shutdownSignal;
		private StatusSemaphore? _statusSemaphore;
		private KioskStatusSource? _statusSource;
		private KioskOperationCoordinator? _coordinator;
		private ILockControllerClient? _lockClient;
		private MainWindowViewModel? _viewModel;
		private IDisposable? _audioPlayer;
		// Neuspela inicijalizacija se završava kroz CompleteShutdown, ali nije uredno gašenje — CleanShutdown ostaje false.
		private bool _startupFailed;
		// Pravljenje zvuka u pozadini (LibVLC) tokom pokretanja.
		private Task<IAudioPlayer>? _audioPlayerCreation;
		// Gašenje je završeno; samo UI nit.
		private bool _shutdownCompleted;
		// v4: gašenje je počelo, odnosno pokretanje je završeno; samo UI nit. Pokretanje čeka uređaje i zvuk van UI niti, a
		// poruke se za to vreme obrađuju, pa gašenje (SIGTERM, zatvaranje prozora, kraj sesije) može da prođe pre nastavka.
		private bool _shutdownStarted;
		private bool _startupCompleted;
		// Zatvaranje veze sa kontrolerom je počelo; samo UI nit.
		private LockControllerShutdown? _lockControllerShutdown;
		// Kanal ka Agentu i njegovo zatvaranje (jedno, i za ugnežđen CompleteShutdown); samo UI nit.
		private AgentPipeServer? _agentPipeServer;
		private Task? _agentPipeStopping;
		// v4: ShutdownApplication je prihvaćen (nit kanala); izlazni kod čita OnExit na UI niti.
		private volatile bool _shutdownByAgentAccepted;

		public async Task StartAsync()
		{
			try {
				await StartCoreAsync();
			}
			catch (Exception ex) when (_shutdownStarted) {
				// v4: greška nastavka posle početka gašenja (npr. tumačenje odgovora uređaja) ne menja ishod: gašenje je uredno i
				// završava se samo, bez poruke i čekanja od 15 s. Log je posle CompleteShutdown zatvoren, pa ide samo u Debug izlaz.
				System.Diagnostics.Debug.WriteLine($"Greška pokretanja posle početka gašenja: {ex.GetExceptionMessages()}");
				if (_audioPlayer == null) {	// preuzet zvuk oslobađa CompleteShutdown
					ReleaseAudioPlayerWhenCreated();
				}
			}
			catch (Exception ex) {
				_startupFailed = true;
				Log.Fatal(ex, $"Inicijalizacija aplikacije nije uspela. Detalji: {ex.GetExceptionMessages()}");
				window.ShowStartupMessage($"Inicijalizacija aplikacije nije uspela: {ex.Message}");
				// Kiosk ne ostaje u stanju bez toka: izlaz sa greškom, ponovni start je posao nadzora (systemd, Agent).
				await Task.Delay(TimeSpan.FromSeconds(15));
				lifetime.Shutdown(1);
			}
		}

		private async Task StartCoreAsync()
		{
			string configPath = ConfigFile("app-configuration.json");
			// v4: nepodešen paketomat — nema konfiguracije (instalacija sa ISO-a, pre portala) ili je oznaka prazna (šablon) —
			// prepoznaje se pre provere sekcija: šablon ne mora da ih ima, a izlaz sa greškom bi uz Restart=always bio petlja.
			// Otisak pre čitanja: upis koji stigne posle njega (i pre praćenja) se vidi kao promena, ne kao početno stanje.
			string? configFingerprint = ConfigurationFingerprint(configPath);
			var appConfiguration = File.Exists(configPath)
				? Utility.ReadConfiguration<AppConfiguration>(configPath, out var exception) ?? throw new Exception("Citanje konfiguracije nije uspelo.", exception)
				: null;
			if (appConfiguration == null) {
				WaitForConfiguration(configPath, configFingerprint, $"nema {configPath}");
				return;
			}
			if (appConfiguration.Locker is { } locker && AppConfiguration.IsUnconfiguredLockerId(locker.LockerId)) {
				WaitForConfiguration(configPath, configFingerprint, "Locker.LockerId je prazan");
				return;
			}

			// Obavezne sekcije se validiraju, a opcione (koje starije konfiguracije nemaju) dobijaju podrazumevane vrednosti.
			var defaultedConfigSections = appConfiguration.NormalizeAndValidate();
			ResolveStatePaths(appConfiguration);

#if DEBUG
			// Simulatori (samo Debug): app-configuration.Simulator.json postoji → uključeni po sekcijama (Simulators/).
			const string simulatorFile = "app-configuration.Simulator.json";
			SimulatorConfiguration? simulators = null;
			if (File.Exists(ConfigFile(simulatorFile))) {
				simulators = Utility.ReadConfiguration<SimulatorConfiguration>(ConfigFile(simulatorFile), out var simException) ??
								throw new Exception($"Citanje {simulatorFile} nije uspelo.", simException);
			}
			const string screenResolutionFile = "app-configuration.ScreenResolution.json";
			if (File.Exists(ConfigFile(screenResolutionFile))) {
				appConfiguration.ScreenResolution = Utility.ReadConfiguration<ScreenResolutionConfiguration>(ConfigFile(screenResolutionFile), out var srException) ??
													throw new Exception($"Citanje {screenResolutionFile} nije uspelo.", srException);
			}
#endif

			var appContext = CreateApplicationContext(appConfiguration);
			if (!StartLogging(appContext, appConfiguration.Locker.LockerId)) {
				return;
			}
			if (defaultedConfigSections.Count > 0) {
				Log.Warning("Konfiguracija: sekcije [{Sections}] ne postoje u app-configuration.json (verovatno starija konfiguracija) — koriste se podrazumevane vrednosti.",
							string.Join(", ", defaultedConfigSections));
			}

			// Broj pretinaca ne mora biti deljiv sa brojem vrata po modulu, ali ne sme preći granicu tipa kontrolera.
			string? boxCountError = LockControllerTypes.ValidateDoorCount(appConfiguration.Locker.ControllerType, appConfiguration.Locker.LockerBoxCount);
			if (boxCountError != null) {
				throw new Exception($"Neispravan broj pretinaca u konfiguraciji: {appConfiguration.Locker.LockerBoxCount}. {boxCountError}");
			}

			var loggerFactory = new SerilogLoggerFactory(Log.Logger);
			ILogger microsoftLogger = loggerFactory.CreateLogger(string.Empty);
			_logger = microsoftLogger;

			// ECR log uz ostale logove (v2: Log\ uz program).
			ECR.Configuration.logDirectory = Path.Combine(_paths.LogDirectory, "ECR");

			// status.lock: ishod prethodne sesije u log, pa početni status ove — pre uređaja, da fajl postoji i kad kontroler
			// nije povezan. Izjava kanala ka Agentu je po nameri (Enabled), ne po ishodu: ostaje i kad konfiguracija nije ispravna
			// ili server ne proradi, da Agent ne bi tiho čitao Busy iz fajla (v2 doc/StatusSemaphore.md). Platforma bira adresu:
			// ime pipe-a (Windows) ili putanja socket-a (Linux).
			var agentCommunication = appConfiguration.AgentCommunication;
			agentCommunication.Enabled ??= PlatformServices.AgentChannelEnabledByDefault;
			var agentChannelAddress = agentCommunication.Enabled == true
										? PlatformServices.SelectAgentChannelAddress(agentCommunication.PipeName ?? "", agentCommunication.SocketPath ?? "")
										: null;
			var statusDeclaration = StatusDeclaration.ForCurrentProcess(agentChannelAddress, microsoftLogger);
			var statusSemaphore = new StatusSemaphore(_paths.StateDirectory, microsoftLogger, statusDeclaration);
			statusSemaphore.InitializeSession();
			_statusSemaphore = statusSemaphore;

			var statusSource = new KioskStatusSource(appConfiguration.Locker.LockerId, microsoftLogger);
			statusSource.Subscribe(status => statusSemaphore.Update(status.Busy, status.WorkflowState, status.Operational, status.Role));
			_statusSource = statusSource;
			var coordinator = new KioskOperationCoordinator(statusSource, microsoftLogger);
			_coordinator = coordinator;

			ILockControllerClient lockClient = appConfiguration.Locker.ControllerType switch {
				LockControllerTypes.NCU16L => CreateNcu16LController(appConfiguration, microsoftLogger),
				LockControllerTypes.NCU24L => CreateNcu24LController(appConfiguration, microsoftLogger),
				LockControllerTypes.Serial => CreateSerialController(appConfiguration, microsoftLogger),
				LockControllerTypes.SerialDailyExpress => CreateSerialDailyExpressController(appConfiguration, microsoftLogger),
				_ => throw new Exception($"Nepoznat tip kontrolera: {appConfiguration.Locker.ControllerType}")
			};
			_lockClient = lockClient;

#if DEBUG
			// Uz Debug pokrenuti TopPos.Debug.Heartbeat (v2) ako heartbeat treba serveru.
			appConfiguration.TopPosService.DisableHeartbeats = true;
#endif
			var serviceClient = new TopPosServiceClient(appConfiguration.TopPosService, appConfiguration.Locker.LockerId, microsoftLogger, CancellationToken.None);

			// Zvuk (LibVLC) se pravi u pozadini dok traju provere uređaja: LibVLC pri pokretanju pretražuje plugin-e (na Windows
			// VM-u bez skraćenog paketa i do 13 s), a UI nit za to vreme ne bi odgovarala. Ne baca izuzetak (bez LibVLC-a: tišina).
			var audioCreation = System.Diagnostics.Stopwatch.StartNew();
			var audioPlayerCreation = Task.Run(() => {
				var player = PlatformServices.CreateAudioPlayer(_paths.ProgramDirectory, microsoftLogger);
				audioCreation.Stop();
				return player;
			});
			_audioPlayerCreation = audioPlayerCreation;

			// Skener je podrazumevano u komandnom režimu (ne prima barkodove do AcceptBarcodes).
			var barcodeScannerClient = new BarcodeScannerClient(appConfiguration.BarcodeScanner, microsoftLogger, CancellationToken.None);
			using (var ctsCheckScanner = new CancellationTokenSource(TimeSpan.FromSeconds(10))) {
				bool scannerPresent = await Task.Run(async () => await barcodeScannerClient.CheckPresence(ctsCheckScanner.Token));
				if (ShutdownDuringStartup()) {
					return;
				}
				if (!scannerPresent) {
					microsoftLogger.LogError($"Barkod skener nije dostupan na portu {appConfiguration.BarcodeScanner.ComPort.PortName}. Barkod funkcionalnost nece biti na raspolaganju.");
				}
				else {
					appConfiguration.General.IsBarcodeScannerAvailable = true;
				}
			}
			barcodeScannerClient.AcceptBarcodes();

			IPosClient? posClient = null;
			if (appConfiguration.PosTerminal.TerminalInstalled) {
#if DEBUG
				if (simulators?.Pos != null) {
					posClient = new SimulatedPosClient(simulators.Pos, microsoftLogger);
					microsoftLogger.LogWarning($"POS terminal: koristi se SIMULATOR iz {simulatorFile} (scenario={simulators.Pos.Scenario}). Pravi ECR/serijski terminal NIJE u upotrebi.");
				}
				else
#endif
				{
					var realPosClient = new PosClient(appConfiguration.PosTerminal, microsoftLogger);
					using var ctsCheckPos = new CancellationTokenSource(TimeSpan.FromSeconds(10));
					bool posPresent = await Task.Run(async () => await realPosClient.CheckPresence(ctsCheckPos.Token));
					if (ShutdownDuringStartup()) {
						return;
					}
					if (!posPresent) {
						microsoftLogger.LogError($"POS uredjaj trenutno nije dostupan na konfigurisanom portu {appConfiguration.PosTerminal.ComPort.PortName}. POS funkcionalnost ce zavisiti od raspolozivosti uredjaja u datom trenutku.");
					}
					posClient = realPosClient;
				}
			}

			// PenPOS je opciona funkcionalnost — bez sekcije PenPosService je isključen.
			var penPosClient = appConfiguration.PenPosService?.IsEnabled == true ? new PenPosServiceClient(appConfiguration.PenPosService, microsoftLogger, CancellationToken.None) : null;
			if (penPosClient != null) {
				using var ctsCheckPenPos = new CancellationTokenSource(TimeSpan.FromSeconds(30));
				var result = await Task.Run(async () => await penPosClient.Initialize(ctsCheckPenPos.Token));
				if (ShutdownDuringStartup()) {
					return;
				}
				if (result == ProcessorResultCode.PinOK) {
					appConfiguration.General.IsPenPOSDeviceAvailable = true;
					microsoftLogger.LogInformation("PenPOS uredjaj inicijalizovan.");
				}
				else if (result?.Severity == ProcessorResultCode.CodeSeverity.Error) {   // npr. pogrešan PIN, zaključan sigurnosni element
					penPosClient = null;
					microsoftLogger.LogError($"PenPOS uredjaj nije dostupan [{result.Code}]. PenPOS funkcionalnost nece biti na raspolaganju.");
				}
			}

			var langManager = new LanguageManager(microsoftLogger);
			langManager.LoadLanguageResources(Path.Combine(_paths.ProgramDirectory, "Languages"), ".lang", "sr");
			string brandDirectory = Path.Combine(_paths.ProgramDirectory, "Brands", appConfiguration.General.Brand);
			langManager.LoadBrandOverrides(brandDirectory, ".lang");

			// Trajanje koraka pokretanja ide u log (posle zvuka sve je na UI niti, a prozor tada ne odgovara).
			var startupStep = System.Diagnostics.Stopwatch.StartNew();
			var audioPlayer = await audioPlayerCreation;
			if (ShutdownDuringStartup()) {
				return;
			}
			_audioPlayer = audioPlayer as IDisposable;
			microsoftLogger.LogInformation("Pokretanje: zvuk u pozadini {Milliseconds} ms, čekanje na njega {Waited} ms",
										   audioCreation.ElapsedMilliseconds, startupStep.ElapsedMilliseconds);
			startupStep.Restart();

			AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
			TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
			Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;

			// Prikaz: tema brenda i ViewModel na UI niti (posle await-a smo na njoj — StartAsync je pozvan sa UI niti).
			BrandTheme.Apply(brandDirectory, App.Current!.Resources);
			var screenSaver = CreateScreenSaver(appConfiguration.ScreenSaver, microsoftLogger);
			_viewModel = new MainWindowViewModel(appConfiguration, lockClient, barcodeScannerClient, serviceClient, posClient, penPosClient,
												 langManager, statusSource, coordinator, audioPlayer, App.FindLanguageImage, appContext, microsoftLogger,
												 screenSaver);
			window.AttachScreenSaver(screenSaver);
			window.SetMouseCursorHideTime(MouseCursorHideTime(appConfiguration.General, microsoftLogger), microsoftLogger);
			window.Attach(_viewModel, appConfiguration.ScreenResolution);
			microsoftLogger.LogInformation("Pokretanje: tema i prikaz (UI nit) {Milliseconds} ms", startupStep.ElapsedMilliseconds);
			startupStep.Restart();

			// Workflow je ožičen na izvor statusa — kanal ka Agentu može da se otvori; spremnost se objavljuje posle njega.
			// Komande Agenta koje menjaju stanje kioska prolaze kroz istog vlasnika kioska (koordinator) kao lokalni ulazi.
			// Dnevnik operacija se učitava pre kanala: sesija prekinuta padom se zaključuje pre prvog zahteva Agenta.
			// v4: provera pre dnevnika — dnevnik pri učitavanju preimenuje tuđe .json fajlove u svom folderu, pa neispravan folder
			// (prazan ili sam folder stanja sa redovima potvrda) ne sme ni da se učita (v2 je dnevnik učitavao pre provere).
			var agentChannelErrors = agentChannelAddress != null ? ValidateAgentChannel(agentCommunication, agentChannelAddress) : [];
			var operationJournal = new AgentOperationJournal(agentCommunication.OperationJournalFolder, microsoftLogger);
			if (agentCommunication.Enabled == true && agentChannelErrors.Count == 0) {
				operationJournal.Initialize(RemoteServiceManager.Recoverers.Concat(RecipientPickupManager.Recoverers).ToDictionary());
			}
			var remoteService = new RemoteServiceManager(operationJournal, statusSource, lockClient, _viewModel.CreateRemoteServiceHost(),
														new RemoteServiceSettings {
															LockerBoxCount = appConfiguration.Locker.LockerBoxCount,
															CommandGap = RemoteServiceSettings.CommandGapFor(appConfiguration.Locker.ControllerType),
															ReceiveTimeout = TimeSpan.FromMilliseconds(appConfiguration.General.DoorStatusResponseTimeout),
															// Praćenje vrata u sesiji (DoorStates): isti modul najviše na 3 s (NCU nema razmak magistrale).
															DoorScanInterval = TimeSpan.FromSeconds(3),
															ServiceDoorNumber = appConfiguration.Locker.ServiceDoorNumber,
														}, microsoftLogger);
			var recipientPickup = new RecipientPickupManager(operationJournal, statusSource, _viewModel.CreateRecipientPickupHost(),
															 new RecipientPickupSettings(appConfiguration.General.MinimumUnlockCodeLength,
																						 appConfiguration.General.MaximumUnlockCodeLength),
															 microsoftLogger);
			// Neevidentirane uplate: broj stavki ide u status (StatusChanged pri promeni), stavke Agent čita i potvrđuje.
			List<IAgentQueryHandler> agentQueries = [new GetCommandResultHandler(remoteService)];
			if (_viewModel.UnrecordedPayments is { } unrecordedPayments) {
				unrecordedPayments.CountChanged += count => statusSource.SetUnrecordedPayments(count);
				statusSource.SetUnrecordedPayments(unrecordedPayments.Count);
				agentQueries.Add(new GetUnrecordedPaymentsHandler(unrecordedPayments));
				agentQueries.Add(new AckUnrecordedPaymentsHandler(unrecordedPayments));
			}
			var agentCommands = new AgentCommandDispatcher([
									new ShutdownApplicationHandler(statusSource, AcceptShutdownByAgent, RequestShutdownByAgent, microsoftLogger),
									new BeginRemoteServiceHandler(remoteService),
									new BeginCourierAssistHandler(remoteService),
									new OpenDoorsHandler(remoteService),
									new EndRemoteServiceHandler(remoteService),
									new RecipientPickupHandler(recipientPickup),
								], microsoftLogger, queries: agentQueries);
			// Servisni ključ: dugme „Održavanje“ i komande vezane za vezu sa Agentom (ugovor ServiceUnlock.md).
			// Bez pokrenutog kanala dugmeta nema (Agent ne može da proverava).
			var serviceUnlock = new ServiceUnlockCoordinator(microsoftLogger);
			StartAgentPipeServer(agentCommunication, agentChannelErrors, statusSource, agentCommands, appContext.VersionLabel ?? appContext.ApplicationVersion,
								 microsoftLogger, serviceUnlock, appConfiguration.General.Brand);
			if (_agentPipeServer != null) {
				_viewModel.ConfigureServiceUnlock(serviceUnlock, (attemptId, layout, tryCommitStart)
					=> remoteService.BeginLocalService(attemptId, layout, agentCommunication.LocalServiceIdleTimeoutSeconds, tryCommitStart));
			}

			statusSource.SetLifecycle(Agent.Contracts.KioskLifecycles.Ready);
			microsoftLogger.LogInformation("Pokretanje: kanal ka Agentu (UI nit) {Milliseconds} ms", startupStep.ElapsedMilliseconds);
			_startupCompleted = true;
		}

		/// <summary>
		/// v4: gašenje je prošlo dok je pokretanje čekalo van UI niti — pokretanje se prekida: bez ViewModel-a, provere vrata i
		/// kanala ka Agentu, a status ostaje ShuttingDown (inače bi nastavak pokrenuo kiosk posle završnog upisa i vratio Ready).
		/// Zvuk koji se još pravi se oslobađa kad nastane. v2 je uređaje proveravao blokirajući UI nit, pa gašenje nije moglo da
		/// uđe između.
		/// </summary>
		private bool ShutdownDuringStartup()
		{
			if (!_shutdownStarted) {
				return false;
			}
			ReleaseAudioPlayerWhenCreated();
			return true;
		}

		/// <summary>Zvuk napravljen u pozadini posle prekida pokretanja se oslobađa kad nastane (LibVLC).</summary>
		private void ReleaseAudioPlayerWhenCreated()
		{
			_ = _audioPlayerCreation?.ContinueWith(created => (created.Result as IDisposable)?.Dispose(), CancellationToken.None,
												   TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
		}

		/// <summary>
		/// Kanal ka Agentu (AgentCommunication). Isključen, neispravno podešen ili zauzeto ime kanala: greška ide u log, a kiosk
		/// radi dalje bez kanala — nema automatskog slabljenja zaštite.
		/// </summary>
		private void StartAgentPipeServer(AgentCommunicationConfiguration configuration, IReadOnlyList<string> errors, KioskStatusSource statusSource,
										  AgentCommandDispatcher commands, string? applicationVersion, ILogger logger,
										  ServiceUnlockCoordinator serviceUnlock, string? brand)
		{
			if (configuration.Enabled != true) {
				logger.LogInformation("AgentCommunication: kanal ka Agentu je isključen.");
				return;
			}
			if (errors.Count > 0) {
				logger.LogError("AgentCommunication: konfiguracija nije ispravna, kanal ka Agentu se NE pokreće: {Errors}", string.Join(" ", errors));
				return;
			}
			try {
				var server = new AgentPipeServer(AgentPipeServerOptions.FromConfiguration(configuration, applicationVersion, brand), statusSource,
												DispatcherLivenessProbe.Create(statusSource), logger, commands, serviceUnlock);
				if (server.Start()) {
					_agentPipeServer = server;
				}
			}
			catch (Exception ex) {
				logger.LogError(ex, "AgentCommunication: kanal ka Agentu nije pokrenut.");
			}
		}

		/// <summary>
		/// Greške podešavanja kanala: zajednički parametri i samo adresa transporta ove platforme; folder dnevnika ne sme biti
		/// sam folder stanja (tu su redovi potvrda i status.lock).
		/// </summary>
		private List<string> ValidateAgentChannel(AgentCommunicationConfiguration configuration, AgentChannelAddress address)
		{
			var errors = configuration.GetValidationErrors(checkPipeName: address.PipeName != null, checkSocketPath: address.SocketPath != null).ToList();
			if (!string.IsNullOrWhiteSpace(configuration.OperationJournalFolder)
				&& Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuration.OperationJournalFolder))
					== Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.StateDirectory))) {
				errors.Add($"AgentCommunication.{nameof(configuration.OperationJournalFolder)} ne sme biti sam folder stanja ({_paths.StateDirectory}).");
			}
			return errors;
		}

		// ShutdownApplication (Agent): redovan izlazak na UI niti — CompleteShutdown zatvara kanal i kontroler i upisuje
		// CleanShutdown. Poziva se van UI niti, posle upisa odgovora Agentu; ne blokira.
		private void RequestShutdownByAgent() => Dispatcher.UIThread.Post(() => lifetime.Shutdown(ShutdownApplicationHandler.ProcessExitCode));

		// v4: prijem ShutdownApplication (vlasništvo Agenta) je konačan, pa se od tog trenutka izlazi sa kodom koji systemd ne
		// ponavlja (OnExit), i kad gašenje pokrene nešto drugo (SIGTERM pre nastavka posle upisa odgovora).
		private KioskLease? AcceptShutdownByAgent(string description)
		{
			var lease = _viewModel!.TryBeginAgentShutdown(description);
			if (lease != null) {
				_shutdownByAgentAccepted = true;
			}
			return lease;
		}

		/// <summary>
		/// Kraj petlje aplikacije: uredan izlazak (<see cref="CompleteShutdown"/>) i izlazni kod. Posle prihvaćenog
		/// ShutdownApplication kod je <see cref="ShutdownApplicationHandler.ProcessExitCode"/> bez obzira na to ko je pozvao
		/// Shutdown; Avalonia uzima kod iz argumenta događaja.
		/// </summary>
		public void OnExit(ControlledApplicationLifetimeExitEventArgs e)
		{
			CompleteShutdown();
			if (_shutdownByAgentAccepted) {
				e.ApplicationExitCode = ShutdownApplicationHandler.ProcessExitCode;
			}
		}

		// Ograničeno čekanje na UI niti: server ne koristi UI nit za gašenje (nastavci su van nje). Ugnežđen poziv (CompleteShutdown)
		// čeka isto zatvaranje. StopAsync ide na pool nit: lock u njegovom sinhronom delu na UI niti ne sme da se ugnezdi.
		private void StopAgentPipeServer()
		{
			if (_agentPipeStopping == null && _agentPipeServer is { } server) {
				_agentPipeStopping = Task.Run(() => server.StopAsync());
			}
			if (_agentPipeStopping == null) {
				return;
			}
			try {
				if (!_agentPipeStopping.Wait(TimeSpan.FromSeconds(3))) {
					_logger?.LogWarning("AgentCommunication: kanal ka Agentu nije zatvoren u roku; gašenje se nastavlja.");
				}
			}
			catch (Exception ex) {
				_logger?.LogWarning(ex, "AgentCommunication: greška pri zatvaranju kanala ka Agentu.");
			}
		}

		/// <summary>
		/// Zahtev za gašenje od sistema (Windows: <c>WM_QUERYENDSESSION</c> — kraj sesije; zatvaranje prozora). Kao v2
		/// <c>OnSessionEnding</c>: gašenje se završi sinhrono, pre odgovora Windows-u, jer posle <c>WM_ENDSESSION</c> proces sme da
		/// nestane u svakom trenutku.
		/// </summary>
		public void OnShutdownRequested(ShutdownRequestedEventArgs e)
		{
			_logger?.LogInformation("Zahtev sistema za gašenje (kraj sesije ili zatvaranje prozora): gašenje programa pre odgovora.");
			CompleteShutdown();
		}

		/// <summary>
		/// Uredan izlazak: prvo gašenje u status, pa zaustavljanje provere vrata, pa zatvaranje veze sa kontrolerom (posle
		/// odgovora na komandu u toku, <see cref="LockControllerShutdown"/>), pa završni upis urednog gašenja u status.lock dok
		/// logger još radi. Ponovljen poziv ne radi ništa; ugnežđen (iz čekanja koje obrađuje poruke) završava preostale korake.
		/// </summary>
		public void CompleteShutdown()
		{
			if (_shutdownCompleted) {
				return;
			}
			if (!_shutdownStarted && !_startupCompleted && !_startupFailed) {
				_logger?.LogInformation("Gašenje tokom pokretanja: pokretanje se prekida.");
			}
			_shutdownStarted = true;

			// Prvo gašenje u status (Agent ga dobija pre prekida veze), pa zatvaranje kanala.
			_statusSource?.SetLifecycle(Agent.Contracts.KioskLifecycles.ShuttingDown);
			_coordinator?.Close();      // nove sesije i operacije se više ne primaju
			StopAgentPipeServer();
			_viewModel?.CloseDeviceStatus();

			if (_lockClient != null) {
				if (_lockControllerShutdown == null) {
					_logger?.LogInformation("Izlazak iz aplikacije: zatvaranje veze sa kontrolerom vrata.");
				}
				_viewModel?.StopDoorWatcher();
				_lockControllerShutdown ??= new LockControllerShutdown(_lockClient, _logger);
				_lockControllerShutdown.Close();
			}

			if (!_startupFailed) {
				_statusSemaphore?.MarkCleanShutdown();
			}

			_audioPlayer?.Dispose();
			// v4: obrada signala (_shutdownSignal) ostaje do izlaska procesa: posle odjave bi SIGTERM tokom zatvaranja loga ili
			// povratka iz Main ugasio proces signalom (143), a ne izlaznim kodom (75 posle ShutdownApplication). Ponovljen signal
			// ovde samo otkazuje podrazumevano gašenje; Shutdown koji zakaže ne radi ništa (gašenje je već u toku).
			Log.CloseAndFlush();
			_singleInstance?.Dispose();
			_shutdownCompleted = true;
		}

		private string ConfigFile(string fileName) => Path.Combine(_paths.ConfigurationDirectory, fileName);

		/// <summary>Relativna imena fajlova stanja iz konfiguracije → folder stanja (v2: radni folder = folder programa).</summary>
		private void ResolveStatePaths(AppConfiguration configuration)
		{
			string state = _paths.StateDirectory;
			configuration.PaymentConfirmationSender.PaymentConfirmationFilename = Path.Combine(state, configuration.PaymentConfirmationSender.PaymentConfirmationFilename);
			if (!string.IsNullOrWhiteSpace(configuration.PaymentConfirmationSender.UnrecordedPaymentsFilename)) {
				configuration.PaymentConfirmationSender.UnrecordedPaymentsFilename = Path.Combine(state, configuration.PaymentConfirmationSender.UnrecordedPaymentsFilename);
			}
			configuration.ServerConfirmationSender.ServerConfirmationFilename = Path.Combine(state, configuration.ServerConfirmationSender.ServerConfirmationFilename);
			configuration.LockerStatusUpdater.ServerStatusFilename = Path.Combine(state, configuration.LockerStatusUpdater.ServerStatusFilename);
			// Prazna vrednost ostaje prazna, da je provera kanala odbije (Path.Combine bi od nje napravio sam folder stanja).
			if (!string.IsNullOrWhiteSpace(configuration.AgentCommunication.OperationJournalFolder)) {
				configuration.AgentCommunication.OperationJournalFolder = Path.Combine(state, configuration.AgentCommunication.OperationJournalFolder);
			}
		}

		/// <summary>
		/// Log (zaglavlje fajla iz <paramref name="appContext"/>, oznaka paketomata u imenu fajla), jedna instanca i prijava
		/// signala za gašenje. False: druga instanca, gašenje je pokrenuto.
		/// </summary>
		private bool StartLogging(ApplicationContext appContext, string logTag)
		{
			// Kontekst pre loga: upisuje se na početku svakog log fajla.
			SerilogHooks.RollingFileHeaderWriter.ApplicationContext = appContext;
			// Referencirano iz serilog.json
			Environment.SetEnvironmentVariable("TOPPOS_LOGFILE_TAG", $"{logTag}-{appContext.GitHash?[^Math.Min(16, appContext.GitHash.Length)..]}");
			Environment.SetEnvironmentVariable("TOPPOS_LOG_DIR", _paths.LogDirectory);

			_singleInstance = PlatformServices.SingleInstanceGuard.TryAcquire();

			Log.Logger = CreateSerilogLogger();

			if (_singleInstance == null) {
				Log.Warning("Druga instanca aplikacije je pokusala da se pokrene. Gasi se.");
				Log.CloseAndFlush();
				_startupFailed = true;
				lifetime.Shutdown(0);
				return false;
			}

			Log.Information("Inicijalizacija.");

			// systemd stop (SIGTERM) i Ctrl+C: uredan izlazak na UI niti, kao kraj Windows sesije u v2. v4: od početka — provere
			// uređaja (skener i POS do 10 s, PenPOS do 30 s) i pravljenje zvuka čekaju van UI niti, a signal pre prijave bi
			// ugasio proces bez završnog upisa u status.lock.
			_shutdownSignal = new ShutdownSignal(signal => Dispatcher.UIThread.Post(() => {
				Log.Information("Signal {Signal}: gašenje programa.", signal);
				lifetime.Shutdown(0);
			}));
			Log.Information("Folderi: program {Program}, konfiguracija {Configuration}, stanje {State}, logovi {Logs}.",
							_paths.ProgramDirectory, _paths.ConfigurationDirectory, _paths.StateDirectory, _paths.LogDirectory);
			DeleteOldLogsInBackground();
			return true;
		}

		/// <summary>v4: logovi stariji od <see cref="LogRetention.MaxAge"/>, van UI niti — pokretanje ih ne čeka.</summary>
		private void DeleteOldLogsInBackground()
		{
			string logDirectory = _paths.LogDirectory;
			_ = Task.Run(() => {
				try {
					var (deleted, errors) = LogRetention.DeleteOld(logDirectory, DateTime.UtcNow);
					if (deleted > 0 || errors.Count > 0) {
						Log.Information("Stari logovi (stariji od {Days} dana): obrisano {Deleted}, nije obrisano {Failed} [{Errors}].",
										LogRetention.MaxAge.TotalDays, deleted, errors.Count, string.Join("; ", errors));
					}
				}
				catch (Exception ex) {
					Log.Warning("Brisanje starih logova nije uspelo: {Error}", ex.GetExceptionMessages());
				}
			});
		}

		/// <summary>
		/// v4: nepodešen paketomat. Bez uređaja, servera, kanala ka Agentu i status.lock: poruka na ekranu i čekanje da se
		/// konfiguracija promeni (upis Agenta posle portala, podesi-kiosk.sh). Tada izlazak sa 0, a servis (Restart=always)
		/// pokreće kiosk sa novom konfiguracijom — Agentu je dovoljan upis, bez restarta. Na Windows-u kiosk posle toga ne
		/// pokreće niko (flota je uvek podešena; nadzor procesa je F7).
		/// </summary>
		/// <param name="initialFingerprint">Otisak iz trenutka odluke (<see cref="ConfigurationFingerprint"/>).</param>
		private void WaitForConfiguration(string configPath, string? initialFingerprint, string reason)
		{
			if (!StartLogging(CreateApplicationContext(null), "nepodesen")) {
				return;
			}
			Log.Warning("Konfiguracija nije spremna ({Reason}): nepodešen paketomat. Kiosk ne pokreće uređaje, server ni kanal ka Agentu i čeka promenu konfiguracije; tada izlazi, a servis ga ponovo pokreće.",
						reason);
			window.ShowStartupMessage("Paketomat još nije podešen: čeka se konfiguracija.");
			// Poruka može da stoji danima (pre portala): čuvar ekrana sa podrazumevanim podešavanjima, uvek dozvoljen.
			var screenSaver = CreateScreenSaver(new ScreenSaverConfiguration(), new SerilogLoggerFactory(Log.Logger).CreateLogger(string.Empty));
			screenSaver.SetAllowed(true);
			window.AttachScreenSaver(screenSaver);
			_startupCompleted = true;
			_ = WatchConfigurationAsync(configPath, initialFingerprint);
		}

		// Na UI niti (nastavci posle await-a), svake 2 s. Nečitljiv fajl (npr. zaključan) se preskače; nečitljiv početni otisak
		// se razlikuje od svakog pravog, pa prvo uspešno čitanje znači izlazak (najviše jedan restart viška).
		private async Task WatchConfigurationAsync(string configPath, string? initialFingerprint)
		{
			using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
			while (await timer.WaitForNextTickAsync()) {
				if (_shutdownStarted) {
					return;
				}
				string? current = ConfigurationFingerprint(configPath);
				if (current == UnreadableConfiguration) {
					continue;
				}
				if (current != initialFingerprint) {
					Log.Information("Konfiguracija promenjena ({File}): izlazak, servis pokreće kiosk sa novom konfiguracijom.", configPath);
					lifetime.Shutdown(0);
					return;
				}
			}
		}

		/// <summary>
		/// v4: čuvar ekrana iz sekcije <c>ScreenSaver</c>; neispravne vrednosti zamenjuju podrazumevane (upozorenje u log), a
		/// podešavanja idu u log jednom, pri startu.
		/// </summary>
		private static ScreenSaverViewModel CreateScreenSaver(ScreenSaverConfiguration settings, ILogger logger)
		{
			foreach (var warning in settings.Normalize(ScreenSaverView.IsValidColor)) {
				logger.LogWarning("Konfiguracija: {Warning}", warning);
			}
			logger.LogInformation("Čuvar ekrana: uključen={Enabled}, posle {Idle} s bez aktivnosti, tekst se pomera na {Move} s, boja {Color}, tekst \"{Text}\".",
								  settings.Enabled, settings.IdleTimeInSeconds, settings.MoveIntervalInSeconds, settings.TextColor, settings.Text);
			return new ScreenSaverViewModel(settings, logger);
		}

		/// <summary>
		/// v4: koliko se kursor miša vidi posle pomeranja miša (<see cref="GeneralConfiguration.MouseCursorHideTimeInSeconds"/>);
		/// vrednost van opsega zamenjuje podrazumevana (upozorenje u log).
		/// </summary>
		private static TimeSpan MouseCursorHideTime(GeneralConfiguration general, ILogger logger)
		{
			int seconds = general.MouseCursorHideTimeInSeconds;
			if (seconds is < 0 or > GeneralConfiguration.MaxMouseCursorHideTimeInSeconds) {
				logger.LogWarning("Konfiguracija: General.{Key} je {Value}, a mora biti 0..{Max}: koristi se {Default}.",
								  nameof(GeneralConfiguration.MouseCursorHideTimeInSeconds), seconds,
								  GeneralConfiguration.MaxMouseCursorHideTimeInSeconds, GeneralConfiguration.DefaultMouseCursorHideTimeInSeconds);
				seconds = GeneralConfiguration.DefaultMouseCursorHideTimeInSeconds;
			}
			if (seconds == 0) {
				logger.LogInformation("Kursor miša: ne prikazuje se.");
			}
			else {
				logger.LogInformation("Kursor miša: vidi se {Seconds} s posle pomeranja miša, dodir ga krije.", seconds);
			}
			return TimeSpan.FromSeconds(seconds);
		}

		private const string UnreadableConfiguration = "?";

		/// <summary>
		/// v4: SHA-256 konfiguracije; null kad fajla nema, <see cref="UnreadableConfiguration"/> kad se ne može pročitati.
		/// Čita uz deljenje upisa i brisanja, da ne smeta zameni fajla (Agent: privremeni fajl, pa preimenovanje).
		/// </summary>
		private static string? ConfigurationFingerprint(string path)
		{
			try {
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				return Convert.ToHexString(SHA256.HashData(stream));
			}
			catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
				return null;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				return UnreadableConfiguration;
			}
		}

		private ApplicationContext CreateApplicationContext(AppConfiguration? configuration)
		{
			var entryAssembly = Assembly.GetEntryAssembly()!;
			// Sadržaj paketomat.ver (uz program) se ispisuje iza imena programa u zagradama.
			string? versionLabel = null;
			string versionFilePath = Path.Combine(_paths.ProgramDirectory, "paketomat.ver");
			if (File.Exists(versionFilePath)) {
				versionLabel = File.ReadAllText(versionFilePath).Trim();
			}
			return new ApplicationContext {
				ApplicationName = entryAssembly.GetName().Name,
				VersionLabel = versionLabel,
				ApplicationVersion = entryAssembly.GetName().Version!.ToString(),
				GitHash = entryAssembly.GetCustomAttribute<GitHashAttribute>()?.Hash ?? "unknown",
				NetFrameworkDescription = RuntimeInformation.FrameworkDescription,
				LockerConfiguration = configuration?.Locker,
				TopPosServiceConfiguration = configuration?.TopPosService,
				PosClientConfiguration = configuration?.PosTerminal,
				BarcodeScannerConfiguration = configuration?.BarcodeScanner
			};
		}

		private Serilog.ILogger CreateSerilogLogger()
		{
			var configuration = new ConfigurationBuilder()
									.AddJsonFile(ConfigFile("serilog.json"), optional: false, reloadOnChange: true)
									.Build();
			return new LoggerConfiguration()
						.ReadFrom.Configuration(configuration)
						.Enrich.With(new RemoveSourceContextEnricher())
#if DEBUG
						.WriteTo.Seq("http://localhost:5341", payloadFormatter: new CompactJsonFormatter())
#endif
						.Enrich.FromLogContext()
						.CreateLogger();
		}

		private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
			=> Log.Error($"{nameof(OnDispatcherUnhandledException)}: UI thread exception: {e.Exception.GetExceptionMessages()}");

		private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
		{
			if (e.ExceptionObject is Exception ex) {
				Log.Error($"{nameof(OnUnhandledException)}: non-UI thread exception: {ex.GetExceptionMessages()}");
			}
			else {
				Log.Error($"{nameof(OnUnhandledException)}: unknown error occured on a non-UI thread: {e.ExceptionObject}");
			}
		}

		private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
		{
			Log.Error($"{nameof(OnUnobservedTaskException)}: an unobserved task exception: {e.Exception.GetExceptionMessages()}");
			e.SetObserved();    // proces ne pada
		}

		private static ILockControllerClient CreateNcu16LController(AppConfiguration appConfiguration, ILogger logger)
		{
			Log.Information($"Kreiranje Ncu16L lock kontrolera: {appConfiguration.Locker.TcpController.IpAddress}:{appConfiguration.Locker.TcpController.Port}");
			return new LockControllerClientNCU16L(appConfiguration.Locker.TcpController, logger);
		}

		private static ILockControllerClient CreateNcu24LController(AppConfiguration appConfiguration, ILogger logger)
		{
			Log.Information($"Kreiranje Ncu24L lock kontrolera: {appConfiguration.Locker.TcpController.IpAddress}:{appConfiguration.Locker.TcpController.Port}");
			return new LockControllerClientNCU24L(appConfiguration.Locker.TcpController, logger);
		}

		private static ILockControllerClient CreateSerialController(AppConfiguration appConfiguration, ILogger logger)
		{
			Log.Information($"Kreiranje serijskog lock kontrolera: {appConfiguration.Locker.ComPort.PortName}");
			return new LockController.Serial.LockControllerClientSerial(appConfiguration.Locker.ComPort, logger);
		}

		private static ILockControllerClient CreateSerialDailyExpressController(AppConfiguration appConfiguration, ILogger logger)
		{
			Log.Information($"Kreiranje DailyExpress serijskog lock kontrolera: {appConfiguration.Locker.ComPort.PortName}");
			return new LockControllerClientSerialDailyExpress(appConfiguration.Locker.ComPort, logger);
		}
	}
}