using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using TopPos.Kiosk;
using TopPos.Kiosk.UI.Controls;
using TopPos.Kiosk.ViewModels;

namespace TopPos.Kiosk.UI
{
	public partial class MainWindow : Window
	{
		public MainWindow()
		{
			InitializeComponent();
			// Zvuk klika na svako dugme (v2: WPF Button.ClickEvent handler na glavnom prozoru).
			AddHandler(Button.ClickEvent, (_, _) => (DataContext as MainWindowViewModel)?.OnButtonPressed(), RoutingStrategies.Bubble, handledEventsToo: true);
			// Čuvar ekrana: dodir i taster pre kiosk-a (tunnel), i kad ih kiosk već obradi.
			AddHandler(PointerPressedEvent, OnPreviewPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
			AddHandler(PointerReleasedEvent, OnPreviewPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
			AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
			// Kursor miša: pomeranje miša ga prikazuje, dodir krije.
			AddHandler(PointerMovedEvent, OnPreviewPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
		}

		// Kursor miša (odluka korisnika 9.12.2026): skriven (Cursor="None" u axaml-u, nasleđuje se na sve kontrole), a prikazuje se
		// dok se miš pomera (RustDesk-ov virtuelni ili USB miš), da operater na daljinu vidi gde klikće. Kupac koristi dodir:
		// dodir ga krije odmah, a bez pomeranja miša se krije posle _mouseCursorHideTime (TimeSpan.Zero: nikad se ne prikazuje).
		private static readonly Cursor __hiddenCursor = new(StandardCursorType.None);
		private static readonly Cursor __mouseCursor = new(StandardCursorType.Arrow);
		private TimeSpan _mouseCursorHideTime = TimeSpan.FromSeconds(GeneralConfiguration.DefaultMouseCursorHideTimeInSeconds);
		private DispatcherTimer? _mouseCursorTimer;
		private ILogger? _mouseCursorLogger;
		// Poslednji položaj miša: događaj bez promene položaja (pokazivač uđe u prozor kad se prozor pojavi ispod njega) ne
		// prikazuje kursor.
		private Point? _lastMousePosition;

		/// <summary>
		/// Koliko se kursor vidi posle poslednjeg pomeranja miša (<see cref="TimeSpan.Zero"/>: nikad se ne prikazuje); prikaz i
		/// skrivanje idu u log (Debug), da se vidi i touchscreen koji se javlja kao miš.
		/// </summary>
		public void SetMouseCursorHideTime(TimeSpan hideTime, ILogger? logger = null)
		{
			_mouseCursorHideTime = hideTime;
			_mouseCursorLogger = logger;
			HideMouseCursor("podešavanje");
		}

		private void OnPreviewPointerMoved(object? sender, PointerEventArgs e)
		{
			if (e.Pointer.Type != PointerType.Mouse || _mouseCursorHideTime <= TimeSpan.Zero) {
				return;
			}
			var position = e.GetPosition(this);
			bool moved = _lastMousePosition is { } last && last != position;
			_lastMousePosition = position;
			if (!moved) {
				return;
			}
			if (!ReferenceEquals(Cursor, __mouseCursor)) {
				Cursor = __mouseCursor;
				_mouseCursorLogger?.LogDebug("Kursor miša: prikazan (pomeranje miša).");
			}
			if (_mouseCursorTimer == null) {
				_mouseCursorTimer = new DispatcherTimer(DispatcherPriority.Normal);
				_mouseCursorTimer.Tick += (_, _) => HideMouseCursor("miš se ne pomera");
			}
			_mouseCursorTimer.Stop();
			_mouseCursorTimer.Interval = _mouseCursorHideTime;
			_mouseCursorTimer.Start();
		}

		private void HideMouseCursor(string reason)
		{
			_mouseCursorTimer?.Stop();
			if (ReferenceEquals(Cursor, __mouseCursor)) {
				_mouseCursorLogger?.LogDebug("Kursor miša: skriven ({Reason}).", reason);
			}
			Cursor = __hiddenCursor;
		}

		private ScreenSaverViewModel? _screenSaver;
		private DispatcherTimer? _screenSaverTimer;
		// Gest buđenja: pokazivači pritisnuti dok je čuvar bio prikazan, ili dok gest traje (drugi prst dok prvi još dodiruje
		// ekran) — guta se i njihovo otpuštanje (dugmad reaguju na otpuštanje). Gest traje dok bar jedan nije otpušten, najviše
		// __wakeGestureLimit: otpuštanje koje ne stigne (izgubljen pokazivač) ne sme trajno da guta dodire.
		private readonly HashSet<int> _screenSaverPointers = [];
		private long _wakeGestureStart;
		private const long __wakeGestureLimitMs = 2000;

		/// <summary>
		/// Čuvar ekrana: sloj na vrhu prozora i otkucaj svake sekunde. Poziva se i dok kiosk čeka konfiguraciju (tada je uvek
		/// dozvoljen); inače kad je dozvoljen odlučuje <see cref="MainWindowViewModel"/>.
		/// </summary>
		public void AttachScreenSaver(ScreenSaverViewModel screenSaver)
		{
			_screenSaver = screenSaver;
			ScreenSaver.DataContext = screenSaver;
			_screenSaverTimer?.Stop();
			_screenSaverTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => screenSaver.Tick());
			_screenSaverTimer.Start();
		}

		protected override void OnClosed(EventArgs e)
		{
			_screenSaverTimer?.Stop();
			_mouseCursorTimer?.Stop();
			base.OnClosed(e);
		}

		// Prvi dodir dok je čuvar prikazan ga samo gasi: ni pritisak ni otpuštanje ne stižu do kiosk-a, kao ni drugi prst istog
		// gesta.
		private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (e.Pointer.Type != PointerType.Mouse) {
				HideMouseCursor("dodir");
			}
			if (_screenSaver == null) {
				return;
			}
			long now = Environment.TickCount64;
			bool inWakeGesture = _screenSaverPointers.Count > 0 && now - _wakeGestureStart < __wakeGestureLimitMs;
			if (!inWakeGesture) {
				_screenSaverPointers.Clear();
			}
			if (_screenSaver.IsShown) {
				if (!inWakeGesture) {
					_wakeGestureStart = now;
				}
				inWakeGesture = true;
			}
			if (inWakeGesture) {
				e.Handled = true;
				_screenSaverPointers.Add(e.Pointer.Id);
			}
			_screenSaver.NotifyActivity();
		}

		private void OnPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
		{
			if (_screenSaverPointers.Remove(e.Pointer.Id)) {
				e.Handled = true;
			}
		}

		private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
		{
			if (_screenSaver == null) {
				return;
			}
			if (_screenSaver.IsShown) {
				e.Handled = true;
			}
			_screenSaver.NotifyActivity();
		}

		/// <summary>Layout po veličini prozora (v2 <c>OnRenderSizeChanged</c>); nasleđuju ga glavni prozor i stranice.</summary>
		protected override void OnSizeChanged(SizeChangedEventArgs e)
		{
			base.OnSizeChanged(e);
			LayoutContent.SetScreenLayout(this, ScreenLayout.FromSize(e.NewSize.Width, e.NewSize.Height));
		}

		/// <summary>
		/// Samo DEBUG (dugme <c>Header.Rotate</c>, v2 <c>ToggleDisplayOrientation</c>): zamenjuje širinu i visinu prozora i
		/// centrira ga na ekranu, za proveru layouta bez rotacije ekrana. Prozor preko celog ekrana prvo postaje običan
		/// (Avalonia ne menja veličinu prozora u FullScreen režimu). Prozor viši ili širi od radne površine se poravnava sa
		/// njenim gornjim, odnosno levim rubom, da zaglavlje (i ovo dugme) ostane na ekranu.
		/// </summary>
		public void ToggleDisplayOrientation()
		{
			var size = ClientSize;
			WindowState = WindowState.Normal;
			Width = size.Height;
			Height = size.Width;
			if (Screens.ScreenFromWindow(this) is { } screen) {
				var area = screen.WorkingArea;
				var scaling = screen.Scaling;
				Position = new PixelPoint(area.X + Math.Max(0, (int) ((area.Width - Width * scaling) / 2)),
										  area.Y + Math.Max(0, (int) ((area.Height - Height * scaling) / 2)));
			}
		}

		/// <summary>Poruka umesto kioska (start, neuspela inicijalizacija).</summary>
		public void ShowStartupMessage(string message)
		{
			StartupMessage.Text = message;
			StartupMessage.IsVisible = true;
			Kiosk.IsVisible = false;
		}

		/// <summary>
		/// Kiosk spreman: ViewModel i veličina prozora. <paramref name="screenResolution"/> (samo Debug,
		/// app-configuration.ScreenResolution.json) daje prozor zadate veličine za razvoj; inače ceo ekran.
		/// </summary>
		public void Attach(MainWindowViewModel viewModel, ScreenResolutionConfiguration? screenResolution)
		{
			DataContext = viewModel;
			StartupMessage.IsVisible = false;
			Kiosk.IsVisible = true;
			if (screenResolution != null) {
				WindowState = WindowState.Normal;
				Width = screenResolution.Width;
				Height = screenResolution.Height;
			}
			else {
				WindowState = WindowState.FullScreen;
			}
		}
	}
}