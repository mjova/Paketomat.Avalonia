using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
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

		/// <summary>
		/// Kursor je sakriven nad celim kiosk-om: prozor ima <c>Cursor="None"</c>, a nijedna kontrola ne postavlja svoj (npr.
		/// TextBox bi iz teme dobio IBeam). Pod cage-om bi se inače video kad se touchscreen prijavi i kao miš.
		/// </summary>
		[AvaloniaFact]
		public void Mouse_cursor_is_hidden_over_whole_kiosk()
		{
			using var kiosk = new Kiosk("Posta");
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = 1280, Height = 800 });
			AssertShown(window, "StartPage.RecipientPickUpPackage", "Start");

			Assert.NotNull(window.Cursor);
			Assert.Equal(new Cursor(StandardCursorType.None).ToString(), window.Cursor.ToString());
			var own = window.GetVisualDescendants().OfType<InputElement>().Where(element => !ReferenceEquals(element.Cursor, window.Cursor)).ToList();
			Assert.True(own.Count == 0, "kontrole sa svojim kursorom: " + string.Join(", ", own.Select(element => element.GetType().Name + " " + element.Name)));
		}

		/// <summary>
		/// Pomeranje miša (operater preko RustDesk-a) prikazuje strelicu nad celim kiosk-om; dodir je krije odmah, a bez
		/// pomeranja se krije posle zadatog vremena.
		/// </summary>
		[AvaloniaFact]
		public void Mouse_movement_shows_cursor_until_touch_or_timeout()
		{
			using var kiosk = new Kiosk("Posta");
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = 1280, Height = 800 });
			AssertShown(window, "StartPage.RecipientPickUpPackage", "Start");
			var hidden = new Cursor(StandardCursorType.None).ToString();
			var arrow = new Cursor(StandardCursorType.Arrow).ToString();
			Assert.NotEqual(hidden, arrow);
			var point = new Point(4, window.ClientSize.Height / 2);

			// Prvi događaj (ulazak pokazivača u prozor, bez pomeranja) ne prikazuje kursor.
			window.MouseMove(point);
			Dispatcher.UIThread.RunJobs();
			Assert.Equal(hidden, window.Cursor!.ToString());
			window.MouseMove(point + new Point(2, 0));
			Dispatcher.UIThread.RunJobs();
			Assert.Equal(arrow, window.Cursor!.ToString());
			var button = FindByAutomationId(window, "StartPage.RecipientPickUpPackage")!;
			Assert.Same(window.Cursor, button.Cursor);

			Tap(window, point);
			Assert.Equal(hidden, window.Cursor!.ToString());

			window.SetMouseCursorHideTime(TimeSpan.FromMilliseconds(300));
			window.MouseMove(point + new Point(1, 0));
			Dispatcher.UIThread.RunJobs();
			Assert.Equal(arrow, window.Cursor!.ToString());
			var elapsed = Stopwatch.StartNew();
			while (window.Cursor!.ToString() != hidden) {
				Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), "kursor se ne krije posle vremena bez pomeranja miša");
				Pump(TimeSpan.FromMilliseconds(50));
			}
		}

		/// <summary>Vreme 0: kursor se ne prikazuje ni kad se miš pomera.</summary>
		[AvaloniaFact]
		public void Zero_hide_time_never_shows_mouse_cursor()
		{
			using var kiosk = new Kiosk("Posta");
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = 1280, Height = 800 });
			AssertShown(window, "StartPage.RecipientPickUpPackage", "Start");
			window.SetMouseCursorHideTime(TimeSpan.Zero);

			window.MouseMove(new Point(10, 10));
			window.MouseMove(new Point(20, 10));
			Dispatcher.UIThread.RunJobs();
			Assert.Equal(new Cursor(StandardCursorType.None).ToString(), window.Cursor!.ToString());
		}

		/// <summary>
		/// Čuvar ekrana prekriva ceo kiosk; prvi dodir (na dugme ispod) ga samo gasi, a sledeći radi kao inače. Van početnog
		/// ekrana se ne pali.
		/// </summary>
		[AvaloniaFact]
		public void Screen_saver_covers_kiosk_and_first_touch_only_hides_it()
		{
			var time = new ManualTime();
			using var bindingErrors = new BindingErrors();
			using var kiosk = new Kiosk("Posta", new ScreenSaverViewModel(new ScreenSaverConfiguration(), null, time));
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = 1280, Height = 800 });
			var screenSaver = kiosk.ScreenSaver!;
			var overlay = FindByAutomationId(window, "ScreenSaver")!;
			Assert.False(overlay.IsVisible);

			ShowScreenSaver(screenSaver, time);
			Assert.True(overlay.IsEffectivelyVisible);
			Assert.Equal(window.ClientSize, overlay.Bounds.Size);
			AssertShown(window, "ScreenSaver.Text", "čuvar ekrana");

			var center = PickUpButtonCenter(window);
			Tap(window, center);
			Pump(TimeSpan.FromMilliseconds(500));	// dugme kreće posle odziva (200 ms)
			Assert.False(screenSaver.IsShown);
			Assert.False(overlay.IsVisible);
			Assert.IsType<StartViewModel>(kiosk.ViewModel.CurrentPage);

			Tap(window, center);
			WaitUntilLeftStart(kiosk, "drugi dodir nije otvorio unos šifre");

			time.Advance(TimeSpan.FromSeconds(ScreenSaverConfiguration.DefaultIdleTimeInSeconds * 2));
			screenSaver.Tick();
			Dispatcher.UIThread.RunJobs();
			Assert.False(screenSaver.IsShown, $"čuvar se upalio na {kiosk.ViewModel.CurrentPageName}");
			Assert.Empty(bindingErrors.Messages);
		}

		/// <summary>
		/// Drugi prst koji dodirne dugme dok prvi (koji je ugasio čuvar) još dodiruje ekran je deo istog gesta buđenja: ni on ne
		/// stiže do kiosk-a. Posle otpuštanja svih prstiju dodir radi kao inače.
		/// </summary>
		[AvaloniaFact]
		public void Second_finger_of_wake_gesture_does_not_reach_kiosk()
		{
			var time = new ManualTime();
			using var kiosk = new Kiosk("Posta", new ScreenSaverViewModel(new ScreenSaverConfiguration(), null, time));
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = 1280, Height = 800 });
			var screenSaver = kiosk.ScreenSaver!;
			ShowScreenSaver(screenSaver, time);
			var center = PickUpButtonCenter(window);
			var empty = new Point(4, window.ClientSize.Height / 2);

			var first = window.TouchBegin(empty);
			Dispatcher.UIThread.RunJobs();
			Assert.False(screenSaver.IsShown);
			Tap(window, center);
			window.TouchEnd(first, empty);
			Pump(TimeSpan.FromMilliseconds(500));
			Assert.IsType<StartViewModel>(kiosk.ViewModel.CurrentPage);

			Tap(window, center);
			WaitUntilLeftStart(kiosk, "dodir posle gesta buđenja nije otvorio unos šifre");
		}

		private static Point PickUpButtonCenter(Window window)
		{
			var button = FindByAutomationId(window, "StartPage.RecipientPickUpPackage")!;
			return button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
		}

		private static void Tap(Window window, Point point)
		{
			var touch = window.TouchBegin(point);
			Dispatcher.UIThread.RunJobs();
			window.TouchEnd(touch, point);
			Dispatcher.UIThread.RunJobs();
		}

		private static void WaitUntilLeftStart(Kiosk kiosk, string message)
		{
			var elapsed = Stopwatch.StartNew();
			while (kiosk.ViewModel.CurrentPage is StartViewModel) {
				Assert.True(elapsed.Elapsed < __startTimeout, message);
				Pump(TimeSpan.FromMilliseconds(10));
			}
		}

		/// <summary>Kontroler nije dostupan pri startu: kiosk je na Start-u sa porukom o kvaru, a čuvar je i tada prekriva.</summary>
		[AvaloniaFact]
		public void Screen_saver_covers_out_of_order_message()
		{
			var time = new ManualTime();
			using var kiosk = new Kiosk("Posta", new ScreenSaverViewModel(new ScreenSaverConfiguration(), null, time), new UnavailableController());
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = 1280, Height = 800 },
									  viewModel => viewModel.IsLockerOperational == false && viewModel.ShowMessage);

			ShowScreenSaver(kiosk.ScreenSaver!, time);
			Assert.True(FindByAutomationId(window, "ScreenSaver")!.IsEffectivelyVisible);
		}

		public static TheoryData<string> Screens => new(__screens.Keys);

		/// <summary>
		/// Paketomat van funkcije od pokretanja (korisnik 26.12.2026): kiosk iz Idle prelazi na Start, stranica je ugašena, a Home
		/// i jezik u zaglavlju primaju dodir kroz sloj poruke o kvaru (ranije je ceo kiosk bio ugašen). Posle izbora jezika i
		/// poruka o kvaru je na izabranom jeziku; dug Home (komanda) otvara status uređaja i u tom stanju.
		/// </summary>
		[AvaloniaTheory]
		[MemberData(nameof(Screens))]
		public void Out_of_order_keeps_home_and_language_usable_and_message_follows_language(string screen)
		{
			var (width, height, _) = __screens[screen];
			using var bindingErrors = new BindingErrors();
			using var kiosk = new Kiosk("Posta", controller: new UnavailableController());
			var window = kiosk.Attach(new ScreenResolutionConfiguration { Width = width, Height = height },
									  viewModel => viewModel.IsLockerOperational == false && viewModel.ShowMessage
												   && viewModel.CurrentPage is StartViewModel);
			Assert.Equal("Paketomat trenutno nije u funkciji.", kiosk.ViewModel.Message);
			Assert.True(kiosk.ViewModel.IsMessageTouchThrough);

			var page = window.GetVisualDescendants().OfType<DockPanel>().First(d => Grid.GetRow(d) == 1 && d.Parent is Grid);
			Assert.False(page.IsEffectivelyEnabled, "stranica mora biti ugašena dok paketomat nije u funkciji");
			AssertTouchReaches(window, "Header.Home");

			Tap(window, AssertTouchReaches(window, "Header.Language"));
			Assert.True(kiosk.ViewModel.ShowLanguageSelector);
			Tap(window, AssertTouchReaches(window, "Language.en"));
			Pump(TimeSpan.FromMilliseconds(200));
			Assert.False(kiosk.ViewModel.ShowLanguageSelector);
			Assert.Equal("The locker is unavailable.", kiosk.ViewModel.Message);
			Assert.True(kiosk.ViewModel.IsMessageTouchThrough);

			kiosk.ViewModel.DisplayDeviceStatusCommand.Execute(null);
			var elapsed = Stopwatch.StartNew();
			while (!kiosk.ViewModel.IsDeviceStatusActive) {
				Assert.True(elapsed.Elapsed < __startTimeout, "status uređaja se nije otvorio dok paketomat nije u funkciji");
				Pump(TimeSpan.FromMilliseconds(10));
			}
			kiosk.ViewModel.DeviceStatus!.CloseCommand.Execute(null);
			while (kiosk.ViewModel.IsDeviceStatusActive) {
				Assert.True(elapsed.Elapsed < __startTimeout, "status uređaja se nije zatvorio");
				Pump(TimeSpan.FromMilliseconds(10));
			}
			Assert.Equal("The locker is unavailable.", kiosk.ViewModel.Message);
			Assert.Empty(bindingErrors.Messages);
		}

		/// <summary>Kontrola je uključena, a dodir u njenom centru stiže baš do nje (ništa je ne prekriva); vraća centar.</summary>
		private static Point AssertTouchReaches(Window window, string automationId)
		{
			var control = FindByAutomationId(window, automationId);
			Assert.True(control is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }, $"{automationId} nije prikazan ili je ugašen");
			var center = control!.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
			var hit = window.InputHitTest(center) as Visual;
			Assert.True(hit != null && (hit == control || hit.GetVisualAncestors().Contains(control)),
						$"dodir u centru {automationId} stiže do {hit?.GetType().Name ?? "ničega"}");
			return center;
		}

		/// <summary>Nepodešen paketomat (poruka bez kiosk-a, može danima): čuvar je uvek dozvoljen.</summary>
		[AvaloniaFact]
		public void Screen_saver_covers_waiting_for_configuration_message()
		{
			var time = new ManualTime();
			// Dug red je širi od uskog uspravnog ekrana (600 px): prelama se i ceo ostaje na ekranu.
			var settings = new ScreenSaverConfiguration {
				TextColor = "Orange",
				Text = "Dodirnite ekran da biste preuzeli ili ostavili paket\nTouch the screen to pick up or drop off a parcel"
			};
			var screenSaver = new ScreenSaverViewModel(settings, null, time);
			var window = new MainWindow { Width = 600, Height = 1024 };
			window.Show();
			try {
				window.ShowStartupMessage("Paketomat još nije podešen: čeka se konfiguracija.");
				window.AttachScreenSaver(screenSaver);
				screenSaver.SetAllowed(true);

				ShowScreenSaver(screenSaver, time);
				Assert.True(FindByAutomationId(window, "ScreenSaver")!.IsEffectivelyVisible);
				var text = (TextBlock) FindByAutomationId(window, "ScreenSaver.Text")!;
				Assert.Equal(Colors.Orange, ((ISolidColorBrush) text.Foreground!).Color);
				for (int move = 0; move < 5; move++) {
					var topLeft = text.TranslatePoint(new Point(0, 0), window)!.Value;
					Assert.True(topLeft.X >= 0 && topLeft.Y >= 0 && topLeft.X + text.Bounds.Width <= 600.5 && topLeft.Y + text.Bounds.Height <= 1024.5,
								$"tekst čuvara ({topLeft}, {text.Bounds.Size}) izlazi iz prozora");
					Assert.True(text.TextLayout.Width <= text.Bounds.Width + 1, $"tekst čuvara je odsečen: {text.TextLayout.Width:0} > {text.Bounds.Width:0}");
					time.Advance(TimeSpan.FromSeconds(ScreenSaverConfiguration.DefaultMoveIntervalInSeconds));
					screenSaver.Tick();
					Dispatcher.UIThread.RunJobs();
				}

				window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
				Dispatcher.UIThread.RunJobs();
				Assert.False(screenSaver.IsShown);
			}
			finally {
				window.Close();
			}
		}

		/// <summary>Dozvoljen tekst od mnogo kratkih redova na niskom ekranu (800x600): manja slova, poslednji red je na ekranu.</summary>
		[AvaloniaFact]
		public void Screen_saver_text_taller_than_screen_gets_smaller_font()
		{
			var time = new ManualTime();
			var settings = new ScreenSaverConfiguration { Text = string.Join('\n', Enumerable.Range(1, 10).Select(line => $"Red {line}")) };
			Assert.Empty(settings.Normalize(_ => true));
			var screenSaver = new ScreenSaverViewModel(settings, null, time);
			var window = new MainWindow { Width = 800, Height = 600 };
			window.Show();
			try {
				window.ShowStartupMessage("Paketomat još nije podešen: čeka se konfiguracija.");
				window.AttachScreenSaver(screenSaver);
				screenSaver.SetAllowed(true);

				ShowScreenSaver(screenSaver, time);
				var text = (TextBlock) FindByAutomationId(window, "ScreenSaver.Text")!;
				Assert.True(text.FontSize < 64, $"veličina slova {text.FontSize}");
				for (int move = 0; move < 3; move++) {
					var topLeft = text.TranslatePoint(new Point(0, 0), window)!.Value;
					Assert.True(topLeft.Y >= 0 && topLeft.Y + text.Bounds.Height <= 600.5, $"tekst čuvara ({topLeft}, {text.Bounds.Size}) izlazi iz prozora");
					Assert.True(text.TextLayout.Height <= text.Bounds.Height + 1, $"tekst čuvara je odsečen: {text.TextLayout.Height:0} > {text.Bounds.Height:0}");
					Assert.Equal(10, text.TextLayout.TextLines.Count);
					time.Advance(TimeSpan.FromSeconds(ScreenSaverConfiguration.DefaultMoveIntervalInSeconds));
					screenSaver.Tick();
					Dispatcher.UIThread.RunJobs();
				}
			}
			finally {
				window.Close();
			}
		}

		private static void ShowScreenSaver(ScreenSaverViewModel screenSaver, ManualTime time)
		{
			time.Advance(TimeSpan.FromSeconds(ScreenSaverConfiguration.DefaultIdleTimeInSeconds));
			screenSaver.Tick();
			Dispatcher.UIThread.RunJobs();
			Assert.True(screenSaver.IsShown, "čuvar ekrana se nije upalio posle roka");
		}

		// UI nit obrađuje poruke dok traje (pozadinski poslovi kiosk-a nastavljaju preko nje).
		private static void Pump(TimeSpan duration)
		{
			var elapsed = Stopwatch.StartNew();
			do {
				Dispatcher.UIThread.RunJobs();
				Thread.Sleep(10);
			} while (elapsed.Elapsed < duration);
			Dispatcher.UIThread.RunJobs();
		}

		/// <summary>Vreme koje se pomera samo iz testa.</summary>
		private sealed class ManualTime : TimeProvider
		{
			private long _ticks = TimeSpan.TicksPerDay;

			public override long TimestampFrequency => TimeSpan.TicksPerSecond;

			public override long GetTimestamp() => _ticks;

			public void Advance(TimeSpan time) => _ticks += time.Ticks;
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

			/// <param name="screenSaver">Čuvar ekrana (kao u <c>KioskHost</c>-u); bez njega ga nema.</param>
			/// <param name="controller">Kontroler brava; podrazumevano sva vrata zatvorena (paketomat u funkciji).</param>
			public Kiosk(string brand, ScreenSaverViewModel? screenSaver = null, ILockControllerClient? controller = null)
			{
				ScreenSaver = screenSaver;
				// Jezgro javlja promene i sa pozadinskih niti (kao u radu, App.OnFrameworkInitializationCompleted).
				UiThread.Dispatcher = new AvaloniaUiDispatcher();
				try {
					(_serviceClient, ViewModel) = Create(brand, controller ?? new ClosedDoorsController());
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

			public ScreenSaverViewModel? ScreenSaver { get; }

			public bool PageChangedOffUiThread { get; private set; }

			private (TopPosServiceClient, MainWindowViewModel) Create(string brand, ILockControllerClient controller)
			{
				BrandTheme.Apply(Path.Combine(AppContext.BaseDirectory, "Brands", brand), App.Current!.Resources);
				var languages = new LanguageManager(null);
				languages.LoadLanguageResources(Path.Combine(AppContext.BaseDirectory, "Languages"), ".lang", "sr");
				languages.LoadBrandOverrides(Path.Combine(AppContext.BaseDirectory, "Brands", brand), ".lang");

				var configuration = Configuration(brand);
				var statusSource = new KioskStatusSource(LockerId, null);
				var serviceClient = new TopPosServiceClient(configuration.TopPosService, LockerId, null, CancellationToken.None);
				var viewModel = new MainWindowViewModel(configuration,
														controller,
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
														NullLogger.Instance,	// redovi potvrda traže logger
														ScreenSaver);
				return (serviceClient, viewModel);
			}

			/// <summary>
			/// Kao <c>KioskHost</c>: prikazan prozor dobija čuvar ekrana, ViewModel i veličinu; vraća ga kad je kiosk spreman
			/// (<paramref name="ready"/>, podrazumevano: početna stranica je prikazana).
			/// </summary>
			public MainWindow Attach(ScreenResolutionConfiguration? screenResolution, Func<MainWindowViewModel, bool>? ready = null)
			{
				ready ??= viewModel => viewModel.CurrentPage is StartViewModel;
				_window = new MainWindow();
				_window.Show();
				if (ScreenSaver != null) {
					_window.AttachScreenSaver(ScreenSaver);
				}
				_window.Attach(ViewModel, screenResolution);
				var elapsed = Stopwatch.StartNew();
				while (!ready(ViewModel)) {
					Assert.True(elapsed.Elapsed < __startTimeout, $"kiosk nije spreman za {__startTimeout.TotalSeconds} s (stranica: {ViewModel.CurrentPageName})");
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

		/// <summary>Kontroler ne odgovara (npr. nije povezan): paketomat je van funkcije.</summary>
		private sealed class UnavailableController : ILockControllerClient
		{
			public int NumberOfDoorsPerController => 16;
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => ValueTask.FromResult<DoorStatusCode[]?>(null);
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, CancellationToken cancellationToken) => CheckDoorMultiple(moduleNumber, null, null, cancellationToken);
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => CheckDoorMultiple(moduleNumber, null, receiveTimeout, cancellationToken);
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, CancellationToken cancellationToken) => ValueTask.FromResult<DoorStatusCode?>(null);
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