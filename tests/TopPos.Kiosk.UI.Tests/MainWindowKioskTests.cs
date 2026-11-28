using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flatsoft.Common;
using Flatsoft.Common.UI;
using Microsoft.Extensions.Logging.Abstractions;
using TopPos.Kiosk.UI.Controls;
using TopPos.Kiosk.ViewModels;
using TopPos.Kiosk.Workflow;
using TopPos.LockController;
using TopPos.Service;
using Xunit;

namespace TopPos.Kiosk.UI.Tests
{
	/// <summary>
	/// Glavni prozor sa pravim <see cref="MainWindowViewModel"/>-om, sklopljenim kao u <c>KioskHost</c>-u: kontroler brava je
	/// lažan (sva vrata zatvorena), server je na adresi koja odbija vezu, a skener, POS i PenPOS nisu povezani. Status vrata
	/// koji server nije primio se aplikaciji ipak javlja, pa kiosk sam prelazi na početnu stranicu.
	/// </summary>
	public class MainWindowKioskTests
	{
		private const string LockerId = "UI-TEST-1";
		private static readonly TimeSpan __startTimeout = TimeSpan.FromSeconds(10);

		/// <summary>Ekran po layoutu glavnog prozora (v2 imena layouta).</summary>
		private static readonly Dictionary<string, (int Width, int Height, ScreenLayout Layout)> __screens = new() {
			["LandscapeLarge"] = (1280, 800, ScreenLayout.LandscapeLarge),
			["LandscapeMedium"] = (1024, 768, new ScreenLayout(false, ScreenSize.Medium)),
			["LandscapeSmall"] = (800, 600, new ScreenLayout(false, ScreenSize.Small)),
			["PortraitLarge"] = (800, 1280, new ScreenLayout(true, ScreenSize.Large)),
			["PortraitMedium"] = (768, 1024, new ScreenLayout(true, ScreenSize.Medium)),
			["PortraitSmall"] = (600, 1024, new ScreenLayout(true, ScreenSize.Small)),
		};

		public static TheoryData<string, string> ScreensInBrands {
			get {
				var data = new TheoryData<string, string>();
				foreach (var screen in __screens.Keys) {
					foreach (var brand in ViewRenderTests.Brands) {
						data.Add(screen, brand.Data);
					}
				}
				return data;
			}
		}

		/// <summary>
		/// Kao <c>KioskHost</c>: tema brenda, tekstovi brenda, ViewModel i <see cref="MainWindow.Attach"/> sa veličinom ekrana.
		/// Pre provere čeka početnu stranicu (podnožje se prikazuje samo uz stranice sa okvirom).
		/// </summary>
		[AvaloniaTheory]
		[MemberData(nameof(ScreensInBrands))]
		public void Attached_kiosk_shows_start_page_and_brand_contact_in_footer(string screen, string brand)
		{
			var (width, height, layout) = __screens[screen];
			using var bindingErrors = new BindingErrors();
			using var kiosk = new Kiosk(brand);
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = width, Height = height });

			Assert.Equal(new Size(width, height), window.ClientSize);
			Assert.Equal(layout, LayoutContent.GetScreenLayout(window));
			AssertShown(window, "StartPage.RecipientPickUpPackage", $"{brand} {screen}");

			var contact = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == ExpectedContact(brand));
			Assert.True(contact.IsEffectivelyVisible, $"{brand} {screen}: kontakt podrške nije vidljiv");
			var topLeft = contact.TranslatePoint(new Point(0, 0), window)!.Value;
			Assert.True(contact.Bounds.Width > 0 && contact.Bounds.Height > 0);
			Assert.True(topLeft.X >= 0 && topLeft.Y >= 0 && topLeft.X + contact.Bounds.Width <= width + 0.5 && topLeft.Y + contact.Bounds.Height <= height + 0.5,
						$"{brand} {screen}: kontakt podrške ({topLeft}, {contact.Bounds.Size}) izlazi iz prozora {width}×{height}");
			// Tekst staje u kontrolu (bez odsečenih cifara), kao u ViewRenderTests.Text_fits_on_fleet_screens.
			var room = new Size(contact.Bounds.Width - contact.Padding.Left - contact.Padding.Right, contact.Bounds.Height - contact.Padding.Top - contact.Padding.Bottom);
			Assert.True(contact.TextLayout.Width <= room.Width + 1 && contact.TextLayout.Height <= room.Height + 1,
						$"{brand} {screen}: kontakt podrške ne staje: {contact.TextLayout.Width:0}×{contact.TextLayout.Height:0} > {room.Width:0}×{room.Height:0}");
			Assert.False(kiosk.PageChangedOffUiThread, "promena stranice je javljena prikazu sa pozadinske niti");
			Assert.Empty(bindingErrors.Messages);
		}

		/// <summary>Bez veličine ekrana (produkcija) prozor ide preko celog ekrana.</summary>
		[AvaloniaFact]
		public void Attached_kiosk_without_screen_resolution_is_full_screen()
		{
			using var kiosk = new Kiosk("Posta");
			var window = kiosk.Attach(screenResolution: null);

			Assert.Equal(WindowState.FullScreen, window.WindowState);
			AssertShown(window, "StartPage.RecipientPickUpPackage", "FullScreen");
		}

		/// <summary>Kontrola postoji, vidi se i ima veličinu (omotač stranice postoji i kad je sadržaj skriven).</summary>
		private static void AssertShown(Window window, string automationId, string context)
		{
			var control = FindByAutomationId(window, automationId);
			Assert.True(control is { IsEffectivelyVisible: true, Bounds.Width: > 0, Bounds.Height: > 0 }, $"{context}: {automationId} nije prikazan");
		}

		/// <summary>Tekst podrške iz <c>sr.lang</c> brenda ako ga brend ima, inače osnovni, sa brojem paketomata.</summary>
		private static string ExpectedContact(string brand)
		{
			const string key = "MainArea.TechnicalSupportContact";
			var brandFile = Path.Combine(AppContext.BaseDirectory, "Brands", brand, "sr.lang");
			var file = File.Exists(brandFile) && Texts(brandFile).ContainsKey(key)
							? brandFile
							: Path.Combine(AppContext.BaseDirectory, "Languages", "sr", "sr.lang");
			return string.Format(Texts(file)[key], LockerId);

			static IReadOnlyDictionary<string, string> Texts(string path)
				=> System.Text.Json.JsonSerializer.Deserialize<LanguageData>(File.ReadAllText(path))!.TextEntries;
		}

		private static Control? FindByAutomationId(Window window, string automationId)
			=> window.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => Avalonia.Automation.AutomationProperties.GetAutomationId(control) == automationId);

		/// <summary>
		/// ViewModel kioska sa lažnim uređajima i glavni prozor; fajlovi redova i statusa u privremenom folderu. Čeka se
		/// sinhrono (UI nit obrađuje poruke i pauzira), da se drugi testovi na istoj UI niti ne umešaju dok kiosk kreće.
		/// Obaveštenja jezgra idu preko Avalonia dispečera samo dok test traje: ViewModel ima pozadinske poslove (slanje statusa
		/// serveru) i posle testa, a dodir <c>Dispatcher.UIThread</c>-a sa pozadinske niti dok se pravi izolovana aplikacija
		/// sledećeg testa vezuje njegov dispečer za pogrešnu nit.
		/// </summary>
		private sealed class Kiosk : IDisposable
		{
			private readonly string _directory = Directory.CreateTempSubdirectory("toppos-ui-").FullName;
			private readonly IUiDispatcher _previousDispatcher = UiThread.Dispatcher;
			private readonly TopPosServiceClient _serviceClient;
			private MainWindow? _window;

			public Kiosk(string brand)
			{
				// Jezgro javlja promene i sa pozadinskih niti (kao u radu, App.OnFrameworkInitializationCompleted).
				UiThread.Dispatcher = new AvaloniaUiDispatcher();
				try {
					(_serviceClient, ViewModel) = Create(brand);
				}
				catch {
					UiThread.Dispatcher = _previousDispatcher;
					throw;
				}
				// Prikaz sme da dobije obaveštenje samo na UI niti (jezgro menja stranicu i sa pozadinske niti, posle pauze provere vrata).
				ViewModel.PropertyChanged += (_, e) => {
					if (e.PropertyName == nameof(MainWindowViewModel.CurrentPage) && !Dispatcher.UIThread.CheckAccess()) {
						PageChangedOffUiThread = true;
					}
				};
			}

			public MainWindowViewModel ViewModel { get; }

			public bool PageChangedOffUiThread { get; private set; }

			private (TopPosServiceClient, MainWindowViewModel) Create(string brand)
			{
				BrandTheme.Apply(Path.Combine(AppContext.BaseDirectory, "Brands", brand), App.Current!.Resources);
				var languages = new LanguageManager(null);
				languages.LoadLanguageResources(Path.Combine(AppContext.BaseDirectory, "Languages"), ".lang", "sr");
				languages.LoadBrandOverrides(Path.Combine(AppContext.BaseDirectory, "Brands", brand), ".lang");

				var configuration = Configuration(brand);
				var statusSource = new KioskStatusSource(LockerId, null);
				var serviceClient = new TopPosServiceClient(configuration.TopPosService, LockerId, null, CancellationToken.None);
				var viewModel = new MainWindowViewModel(configuration,
														new ClosedDoorsController(),
														new BarcodeScannerClient(configuration.BarcodeScanner, null, CancellationToken.None),
														serviceClient,
														posClient: null,
														penPosServiceClient: null,
														languages,
														statusSource,
														new KioskOperationCoordinator(statusSource, null),
														new SilentAudioPlayer(),
														App.FindLanguageImage,
														applicationContext: null,
														NullLogger.Instance);	// redovi potvrda traže logger
				return (serviceClient, viewModel);
			}

			/// <summary>Kao <c>KioskHost</c>: prikazan prozor dobija ViewModel i veličinu; vraća ga kad je početna stranica prikazana.</summary>
			public MainWindow Attach(ScreenResolutionConfiguration? screenResolution)
			{
				_window = new MainWindow();
				_window.Show();
				_window.Attach(ViewModel, screenResolution);
				var elapsed = Stopwatch.StartNew();
				while (ViewModel.CurrentPage is not StartViewModel) {
					Assert.True(elapsed.Elapsed < __startTimeout, $"početna stranica nije prikazana za {__startTimeout.TotalSeconds} s (stranica: {ViewModel.CurrentPageName})");
					Dispatcher.UIThread.RunJobs();
					Thread.Sleep(10);
				}
				Dispatcher.UIThread.RunJobs();
				return _window;
			}

			/// <summary>
			/// Provera vrata staje, a ViewModel se odvezuje od prikaza i od servisnog klijenta (traka napretka pri svakom pokušaju
			/// slanja statusa) pre vraćanja dispečera: pozadinski poslovi traju i posle testa, a njihova obaveštenja tada nemaju
			/// koga da dotaknu. Callback-ovi klijenta se zovu pod njegovim semaforom, pa jedan zahtev posle odvezivanja (server
			/// odbija vezu odmah) sačeka i callback koji je zahtev u toku već preuzeo.
			/// </summary>
			public void Dispose()
			{
				ViewModel.StopDoorWatcher();
				_serviceClient.OnRequestStart = null;
				_serviceClient.OnRequestEnd = null;
				Assert.True(Task.Run(async () => await _serviceClient.CourierLogin("barijera", CancellationToken.None)).Wait(TimeSpan.FromSeconds(10)),
							"zahtev u toku ka serveru se nije završio za 10 s");
				if (_window != null) {
					_window.DataContext = null;
					_window.Close();
				}
				Dispatcher.UIThread.RunJobs();
				UiThread.Dispatcher = _previousDispatcher;
				try {
					Directory.Delete(_directory, recursive: true);
				}
				catch (IOException) {
					// red potvrda može još da drži fajl; privremeni folder ostaje
				}
			}

			private AppConfiguration Configuration(string brand) => new() {
				General = new GeneralConfiguration { Brand = brand, OperationTimeout = 60000, CurrencyDisplayName = "RSD", MinimumUnlockCodeLength = 4 },
				Locker = new LockerConfiguration {
					LockerId = LockerId, LockerBoxCount = 16, ReadWriteTimeout = 1000, DoorWatcherFrequency = 60000,
					GetMultipleDoorStatusCooldown = 50,	// posle pauze provera vrata nastavlja na pozadinskoj niti, kao u radu (2500)
					ControllerType = LockControllerTypes.NCU24L
				},
				LockerStatusUpdater = new LockerStatusUpdaterConfiguration { ServerStatusFilename = Path.Combine(_directory, "ServerStatus.json") },
				PaymentConfirmationSender = new PaymentConfirmationSenderConfiguration { PaymentConfirmationFilename = Path.Combine(_directory, "PaymentConfirmation.json") },
				ServerConfirmationSender = new ServerConfirmationSenderConfiguration { ServerConfirmationFilename = Path.Combine(_directory, "ServerConfirmations.json") },
				// Port 9 (discard) na lokalnoj mašini odbija vezu odmah; heartbeat isključen.
				TopPosService = new TopPosServiceConfiguration { BaseUrl = "http://127.0.0.1:9/", PathPrefix = "api", RequestTimeout = 1000, HeartbeatFrequency = 60000, DisableHeartbeats = true },
				PosTerminal = new PosTerminalConfiguration { TerminalInstalled = false },
				BarcodeScanner = new BarcodeScannerConfiguration { ComPort = new ComPortConfiguration { PortName = "COM-NONE" } },
				PenPosService = new(),
				Alarm = new(),
				AgentCommunication = new(),
			};
		}

		private sealed class SilentAudioPlayer : IAudioPlayer
		{
			public void Play(string audioFileName) { }
			public void Reset() { }
		}

		/// <summary>Sva vrata zatvorena; otvaranje se u ovim testovima ne poziva.</summary>
		private sealed class ClosedDoorsController : ILockControllerClient
		{
			public int NumberOfDoorsPerController => 16;
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken)
				=> ValueTask.FromResult<DoorStatusCode[]?>(Enumerable.Repeat(DoorStatusCode.Closed, NumberOfDoorsPerController).ToArray());
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, CancellationToken cancellationToken) => CheckDoorMultiple(moduleNumber, null, null, cancellationToken);
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => CheckDoorMultiple(moduleNumber, null, receiveTimeout, cancellationToken);
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, CancellationToken cancellationToken) => ValueTask.FromResult<DoorStatusCode?>(DoorStatusCode.Closed);
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => CheckDoorSingle(doorNumber, cancellationToken);
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => CheckDoorSingle(doorNumber, cancellationToken);
			public ValueTask<DoorStatusCode?> OpenDoorSingle(int doorNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> OpenDoorSingle(int doorNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> OpenDoorSingle(int doorNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorOpenAttempt> OpenDoorOnce(int doorNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode[]?> OpenDoorMultiple(int moduleNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode[]?> OpenDoorMultiple(int moduleNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode[]?> OpenDoorMultiple(int moduleNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
		}
	}
}