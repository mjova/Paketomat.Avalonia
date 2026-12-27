using Microsoft.Extensions.Logging;
using Flatsoft.Common;
using Flatsoft.Common.UI;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.AgentCommunication;

namespace TopPos.Kiosk.ViewModels
{
	/// <summary>
	/// Stranica servisne sesije Agenta (<see cref="RemoteServiceSession"/>): prijava servisera kodom (tastatura ili QR sa
	/// skenera), zatim crtež rasporeda kao u <c>TopPos.Technician</c> (vertikale, boksovi po redu, visina po veličini) sa
	/// otvaranjem pojedinačnih vrata, vertikale ili svih vrata, i kraj u dva dodira.
	///
	/// Pomoć kuriru (<see cref="RemoteServiceSession.IsCourierAssist"/>) je ista stranica sa drugim prikazom: prijava kurira
	/// kodom od <see cref="CourierAssistLimits.PresenceCodeLength"/> cifara, zatim samo „Operater je preuzeo kontrolu", ishod
	/// poslednjeg otvaranja iz portala, kvar modula i odbrojavanje roka — bez rasporeda, dugmadi za otvaranje i kraja (kraj je
	/// iz portala ili istekom roka; izmena zahteva 22.12.2026).
	///
	/// Stanje se čita iz sesije pri svakoj njenoj promeni i jednom u sekundi (odbrojavanje). Promene sesije stižu sa
	/// pool niti, a svojstva se menjaju i odatle (v4: PropertyChanged ide na UI nit kroz UiThread); kolekcije se prave jednom, pri
	/// vezivanju sesije, pre prikaza stranice.
	/// </summary>
	public sealed class RemoteServiceViewModel : ViewModelBase, IWorkflowViewModel
	{
		private static readonly TimeSpan __refreshInterval = TimeSpan.FromSeconds(1);

		private readonly BarcodeScannerClient _barcodeScannerClient;
		private readonly string _lockerId;
		private readonly TimeProvider _timeProvider;
		private readonly Lock _refreshLock = new();
		private RemoteServiceSession? _session;
		private Dictionary<int, RemoteServiceBoxViewModel> _boxesByDoor = [];
		private ITimer? _refreshTimer;
		private bool _endConfirmPending;
		private int _endConfirmVersion;     // verzija otvaranja uz prikazani spisak vrata (RemoteServiceSession.DoorsPossiblyOpen)

		public RemoteServiceViewModel(BarcodeScannerClient barcodeScannerClient, LanguageManager langManager, string lockerId, ILogger? logger,
									  TimeProvider? timeProvider = null)
			: base(langManager, logger)
		{
			_barcodeScannerClient = barcodeScannerClient;
			_lockerId = lockerId;
			_timeProvider = timeProvider ?? TimeProvider.System;
			_serviceKeypad = new NumericKeypadViewModel(langManager, "RemoteServicePage.CodePlaceholder") {
								MinimumCodeLength = RemoteServiceLimits.MinPresenceCodeLength,
								MaximumCodeLength = RemoteServiceLimits.MaxPresenceCodeLength,
							};
			// Kod pomoći kuriru operater diktira preko telefona: tačno 6 cifara.
			_courierKeypad = new NumericKeypadViewModel(langManager, "RemoteServicePage.Courier.CodePlaceholder") {
								RequiredCodeLength = CourierAssistLimits.PresenceCodeLength,
								MaximumCodeLength = CourierAssistLimits.PresenceCodeLength,
							};
			_keypad = _serviceKeypad;
			// Servisna sesija na ključ bez rasporeda: broj vrata na tastaturi (ugovor ServiceUnlock.md, mogućnost (c)).
			this.DoorKeypad = new NumericKeypadViewModel(langManager, "RemoteServicePage.DoorEntry.Placeholder") { AllowLeadingZero = false };
			this.OpenAllCommand = AsyncCommand.Create(() => OpenAsync(null, all: true));
			this.EndCommand = AsyncCommand.Create(EndAsync);
		}

		private readonly NumericKeypadViewModel _serviceKeypad;
		private readonly NumericKeypadViewModel _courierKeypad;

		private NumericKeypadViewModel _keypad;
		/// <summary>Tastatura prijave za vrstu sesije (menja je <see cref="Bind"/>).</summary>
		public NumericKeypadViewModel Keypad {
			get => _keypad;
			private set => SetProperty(ref _keypad, value);
		}

		private bool _isCourierAssist;
		/// <summary>Sesija je pomoć kuriru (<see cref="RemoteServiceKinds.CourierAssist"/>).</summary>
		public bool IsCourierAssist {
			get => _isCourierAssist;
			private set {
				if (SetProperty(ref _isCourierAssist, value)) {
					OnPropertyChanged(nameof(LoginTitle));
					OnPropertyChanged(nameof(LoginInstructions));
				}
			}
		}

		private bool _isLocalService;
		/// <summary>Sesija otključana servisnim ključem (<see cref="RemoteServiceKinds.LocalService"/>).</summary>
		public bool IsLocalService {
			get => _isLocalService;
			private set {
				if (SetProperty(ref _isLocalService, value)) {
					OnPropertyChanged(nameof(ActiveTitle));
				}
			}
		}

		private bool _isDoorEntry;
		/// <summary>Sesija na ključ bez rasporeda: umesto crteža unos broja vrata.</summary>
		public bool IsDoorEntry {
			get => _isDoorEntry;
			private set {
				if (SetProperty(ref _isDoorEntry, value)) {
					OnPropertyChanged(nameof(IsLayoutVisible));
				}
			}
		}

		public bool IsLayoutVisible => !_isDoorEntry;

		/// <summary>Tastatura za broj vrata (<see cref="IsDoorEntry"/>).</summary>
		public NumericKeypadViewModel DoorKeypad { get; }

		/// <summary>Naslov posle prijave servisera, sa brojem paketomata.</summary>
		public string ActiveTitle => this[_isLocalService ? "RemoteServicePage.LocalTitle" : "RemoteServicePage.ActiveTitle"].Replace("%s", _lockerId);

		/// <summary>Pomoć kuriru posle prijave: operater otvara vrata iz portala.</summary>
		public string CourierTitle => this["RemoteServicePage.Courier.ActiveTitle"];

		/// <summary>Broj paketomata ispod naslova pomoći kuriru (kurir ga čita operateru).</summary>
		public string CourierLockerText => this["RemoteServicePage.Courier.Locker"].Replace("%s", _lockerId);

		public string LoginTitle => this[_isCourierAssist ? "RemoteServicePage.Courier.LoginTitle" : "RemoteServicePage.LoginTitle"];

		public string LoginInstructions => this[_isCourierAssist ? "RemoteServicePage.Courier.LoginInstructions" : "RemoteServicePage.LoginInstructions"];

		protected override void OnLanguageChanged()
		{
			base.OnLanguageChanged();
			OnPropertyChanged(nameof(ActiveTitle));
			OnPropertyChanged(nameof(CourierTitle));
			OnPropertyChanged(nameof(CourierLockerText));
			OnPropertyChanged(nameof(LoginTitle));
			OnPropertyChanged(nameof(LoginInstructions));
		}

		public IAsyncCommand OpenAllCommand { get; }

		public IAsyncCommand EndCommand { get; }

		private IReadOnlyList<RemoteServiceColumnViewModel> _columns = [];
		public IReadOnlyList<RemoteServiceColumnViewModel> Columns {
			get => _columns;
			private set => SetProperty(ref _columns, value);
		}

		private IReadOnlyList<RemoteServiceBoxViewModel> _boxes = [];
		public IReadOnlyList<RemoteServiceBoxViewModel> Boxes {
			get => _boxes;
			private set => SetProperty(ref _boxes, value);
		}

		private double _canvasWidth;
		public double CanvasWidth {
			get => _canvasWidth;
			private set => SetProperty(ref _canvasWidth, value);
		}

		private double _canvasHeight;
		public double CanvasHeight {
			get => _canvasHeight;
			private set => SetProperty(ref _canvasHeight, value);
		}

		private bool _isAwaitingTechnician;
		/// <summary>Faza prijave: tastatura i skener.</summary>
		public bool IsAwaitingTechnician {
			get => _isAwaitingTechnician;
			private set => SetProperty(ref _isAwaitingTechnician, value);
		}

		private bool _isActive;
		/// <summary>Serviser je prijavljen: crtež rasporeda i dugmad.</summary>
		public bool IsActive {
			get => _isActive;
			private set => SetProperty(ref _isActive, value);
		}

		private bool _isCourierActive;
		/// <summary>Kurir je prijavljen: samo poruke, bez rasporeda i dugmeta za kraj.</summary>
		public bool IsCourierActive {
			get => _isCourierActive;
			private set => SetProperty(ref _isCourierActive, value);
		}

		private bool _canEnd;
		/// <summary>Dugme kraja (samo servisna sesija) radi dok nijedno otvaranje ne teče i sesija se ne završava.</summary>
		public bool CanEnd {
			get => _canEnd;
			private set => SetProperty(ref _canEnd, value);
		}

		private string? _lastOpeningText;
		/// <summary>Pomoć kuriru: ishod poslednjeg otvaranja iz portala („Otvorena su vrata 5").</summary>
		public string? LastOpeningText {
			get => _lastOpeningText;
			private set => SetProperty(ref _lastOpeningText, value);
		}

		private bool _lastOpeningFailed;
		/// <summary>Poslednje otvaranje nije potvrđeno (drugi izgled poruke).</summary>
		public bool LastOpeningFailed {
			get => _lastOpeningFailed;
			private set => SetProperty(ref _lastOpeningFailed, value);
		}

		private bool _canOpen;
		/// <summary>Dugmad za otvaranje i kraj rade samo dok nijedno otvaranje ne teče i sesija se ne završava.</summary>
		public bool CanOpen {
			get => _canOpen;
			private set => SetProperty(ref _canOpen, value);
		}

		private string? _countdownText;
		public string? CountdownText {
			get => _countdownText;
			private set => SetProperty(ref _countdownText, value);
		}

		private string? _attemptsText;
		public string? AttemptsText {
			get => _attemptsText;
			private set => SetProperty(ref _attemptsText, value);
		}

		private string? _infoText;
		/// <summary>Šta kiosk upravo radi (otvara vrata, proverava stanje na kraju).</summary>
		public string? InfoText {
			get => _infoText;
			private set => SetProperty(ref _infoText, value);
		}

		private string? _moduleErrorText;
		/// <summary>Moduli koji ne odgovaraju (i pri početku sesije); stoji na ekranu dok sesija traje.</summary>
		public string? ModuleErrorText {
			get => _moduleErrorText;
			private set => SetProperty(ref _moduleErrorText, value);
		}

		private string? _noticeText;
		/// <summary>Ishod poslednje radnje servisera (pogrešan kod, otvaranje u toku, potvrda kraja).</summary>
		public string? NoticeText {
			get => _noticeText;
			private set => SetProperty(ref _noticeText, value);
		}

		private string? _endButtonText;
		public string? EndButtonText {
			get => _endButtonText;
			private set => SetProperty(ref _endButtonText, value);
		}

		/// <summary>Sesija koju stranica prikazuje; poziva se pre <see cref="Activate"/>.</summary>
		public void Bind(RemoteServiceSession session)
		{
			Unbind();
			_session = session;
			_endConfirmPending = false;
			this.IsCourierAssist = session.IsCourierAssist;
			this.IsLocalService = session.IsLocalService;
			this.IsDoorEntry = session.IsLocalService && session.Layout.Count == 0;
			// Jedna cifra više od najvećeg broja vrata i bez vodeće nule (AllowLeadingZero): predugačak unos ostaje van opsega i
			// odbija se ceo, ne skraćuje se u drugi broj (100 ne sme da postane 10, ni 0012 vrata 1; Codex, 27.12.2026).
			this.DoorKeypad.MaximumCodeLength = $"{session.LockerBoxCount}".Length + 1;
			this.Keypad = session.IsCourierAssist ? _courierKeypad : _serviceKeypad;
			BuildLayout(session);
			this.NoticeText = null;
			session.Changed += OnSessionChanged;
			Refresh();
		}

		public void Activate()
		{
			_logger?.LogInformation($"{GetType().Name}: aktivacija (sesija {_session?.SessionId}).");
			_barcodeScannerClient.ProcessBarcode = this.HandleScannedBarcode;
			this.Keypad.HandleCodeConfirmed = this.HandleCodeConfirmed;
			this.Keypad.Clear();
			this.DoorKeypad.HandleCodeConfirmed = this.HandleDoorEntered;
			this.DoorKeypad.Clear();
			_refreshTimer = _timeProvider.CreateTimer(_ => Refresh(), null, __refreshInterval, __refreshInterval);
		}

		public void Deactivate()
		{
			_logger?.LogInformation($"{GetType().Name}: deaktivacija (sesija {_session?.SessionId}).");
			_barcodeScannerClient.ProcessBarcode = null;
			this.Keypad.HandleCodeConfirmed = null;
			this.Keypad.Clear();
			this.DoorKeypad.HandleCodeConfirmed = null;
			this.DoorKeypad.Clear();
			_refreshTimer?.Dispose();
			_refreshTimer = null;
			Unbind();
		}

		/// <summary>Dodir bilo gde na stranici produžava rok neaktivnosti.</summary>
		public void Touch() => _session?.Touch();

		private void Unbind()
		{
			if (_session != null) {
				_session.Changed -= OnSessionChanged;
				_session = null;
			}
		}

		private void OnSessionChanged() => Refresh();

		private void BuildLayout(RemoteServiceSession session)
		{
			var columns = new List<RemoteServiceColumnViewModel>();
			var boxes = new List<RemoteServiceBoxViewModel>();
			double height = 0;
			int index = 0;
			// Vertikala bez ijednih vrata ovog kiosk-a se ne crta; vertikale se ređaju bez rupa.
			foreach (var column in session.Layout.GroupBy(b => b.Column).OrderBy(g => g.Key)) {
				double x = index++ * RemoteServiceBoxViewModel.ColumnWidth;
				double y = RemoteServiceColumnViewModel.HeaderHeight;
				var columnBoxes = new List<RemoteServiceBoxViewModel>();
				foreach (var box in column.OrderBy(b => b.Row)) {
					var boxViewModel = new RemoteServiceBoxViewModel(box, x, y, door => OpenAsync([door], all: false));
					columnBoxes.Add(boxViewModel);
					y += boxViewModel.Height;
				}
				height = Math.Max(height, y);
				boxes.AddRange(columnBoxes);
				columns.Add(new RemoteServiceColumnViewModel(column.Key, x, columnBoxes.Select(b => b.DoorNumber).ToList(),
															 this[$"RemoteServicePage.Column"].Replace("%s", $"{column.Key}"),
															 this["RemoteServicePage.ColumnOpenAll"].Replace("%s", $"{columnBoxes.Count}"),
															 doors => OpenAsync(doors, all: false)));
			}
			_boxesByDoor = boxes.ToDictionary(b => b.DoorNumber);
			this.CanvasWidth = Math.Max(1, index) * RemoteServiceBoxViewModel.ColumnWidth;
			this.CanvasHeight = Math.Max(height, RemoteServiceColumnViewModel.HeaderHeight);
			this.Columns = columns;
			this.Boxes = boxes;
		}

		private void Refresh()
		{
			lock (_refreshLock) {
				var session = _session;
				if (session == null) {
					return;
				}
				var phase = session.Phase;
				bool ending = session.IsEnding || phase == RemoteServicePhases.Ended;
				bool opening = session.IsOpening;
				var now = _timeProvider.GetUtcNow();
				// Kraj iz portala ili zbog isteka dok stoji poziv na potvrdu: dugme „Potvrdi kraj" više ne postoji. Otvaranje (i iz
				// portala) menja vrata koja su možda otvorena, pa prikazani spisak više ne važi.
				if ((ending || opening) && _endConfirmPending) {
					_endConfirmPending = false;
					this.NoticeText = null;
				}

				this.IsAwaitingTechnician = phase == RemoteServicePhases.AwaitingTechnician && !ending;
				// Pomoć kuriru posle prijave ostaje na svom ekranu do kraja (i dok se čita stanje vrata).
				bool active = phase == RemoteServicePhases.Active || (ending && session.LastOutcomeByDoor.Count > 0);
				bool courierActive = session.IsCourierAssist && (phase == RemoteServicePhases.Active || (ending && session.IsAuthenticated));
				this.IsActive = active && !session.IsCourierAssist;
				this.IsCourierActive = courierActive;
				this.CanOpen = phase == RemoteServicePhases.Active && !ending && !opening && !session.IsCourierAssist;
				this.CanEnd = phase == RemoteServicePhases.Active && !ending && !opening && !session.IsCourierAssist;
				this.AttemptsText = this["RemoteServicePage.AttemptsLeft"].Replace("%s", $"{session.RemainingAuthAttempts}");
				this.CountdownText = ending ? null
					: phase == RemoteServicePhases.AwaitingTechnician
						? this["RemoteServicePage.AuthCountdown"].Replace("%s", Format(session.AuthDeadline - now))
						: opening ? null : this["RemoteServicePage.IdleCountdown"].Replace("%s", Format(session.IdleDeadline - now));
				var doorInProgress = session.DoorInProgress;
				this.InfoText = ending ? this["RemoteServicePage.Ending"]
							  : doorInProgress is { } door ? this["RemoteServicePage.Opening"].Replace("%s", $"{door}")
							  : null;
				var failedModules = session.FailedModules;
				this.ModuleErrorText = failedModules.Count == 0 ? null
					: this["RemoteServicePage.ModuleError"].Replace("%s", string.Join(", ", failedModules));
				this.EndButtonText = this[_endConfirmPending ? "RemoteServicePage.EndConfirm" : "RemoteServicePage.End"];
				var lastOpening = session.IsCourierAssist || _isDoorEntry ? session.LastOpening : null;
				this.LastOpeningFailed = lastOpening is { Outcome: not DoorOpenOutcomes.OpenConfirmed };
				this.LastOpeningText = lastOpening == null ? null : LastOpeningTextOf(lastOpening);

				var outcomes = session.LastOutcomeByDoor;
				var doorStates = session.DoorStateByDoor;
				foreach (var box in _boxesByDoor.Values) {
					var state = box.DoorNumber == doorInProgress ? RemoteServiceBoxState.Opening
							  : outcomes.TryGetValue(box.DoorNumber, out var outcome) ? StateOf(outcome)
							  : RemoteServiceBoxState.NotOpened;
					// Otvorena (ili možda otvorena) vrata koja je praćenje posle toga očitalo kao zatvorena.
					if (state is RemoteServiceBoxState.Open or RemoteServiceBoxState.Unknown
						&& doorStates.TryGetValue(box.DoorNumber, out var doorState) && doorState == DoorStateValues.Closed) {
						state = RemoteServiceBoxState.Closed;
					}
					box.SetState(state, StatusTextOf(state));
				}
			}
		}

		private async ValueTask<bool> HandleCodeConfirmed(string code)
		{
			var session = _session;
			if (session == null) {
				return false;
			}
			PresenceCodeResult result;
			try {
				result = await session.SubmitPresenceCodeAsync(code).ConfigureAwait(false);
			}
			catch (Exception ex) {
				// Pozivalac je async void handler tastature: neuhvaćen izuzetak bi oborio proces.
				_logger?.LogError(ex, $"{GetType().Name}: provera koda nije uspela");
				return false;
			}
			this.Keypad.Clear();
			this.NoticeText = result switch {
				PresenceCodeResult.Rejected => this["RemoteServicePage.WrongCode"].Replace("%s", $"{session.RemainingAuthAttempts}"),
				PresenceCodeResult.Failed => this["RemoteServicePage.AuthFailed"],
				_ => null,
			};
			Refresh();
			return result == PresenceCodeResult.Accepted;
		}

		// Broj vrata sa tastature (sesija na ključ bez rasporeda): otvaranje kao dodir na crtežu.
		private async ValueTask<bool> HandleDoorEntered(string code)
		{
			var session = _session;
			if (session == null) {
				return false;
			}
			this.DoorKeypad.Clear();
			if (!int.TryParse(code, out var door) || door < 1 || door > session.LockerBoxCount) {
				session.Touch();
				this.NoticeText = this["RemoteServicePage.DoorEntry.Invalid"].Replace("%s", $"{session.LockerBoxCount}");
				Refresh();
				return false;
			}
			try {
				await OpenAsync([door], all: false).ConfigureAwait(false);
			}
			catch (Exception ex) {
				// Pozivalac je async void handler tastature: neuhvaćen izuzetak bi oborio proces.
				_logger?.LogError(ex, $"{GetType().Name}: otvaranje vrata {door} sa tastature nije uspelo");
				return false;
			}
			return true;
		}

		// QR sa telefona servisera nosi isti broj kao kod na portalu. Posle prijave skener se ne koristi.
		private async ValueTask<bool> HandleScannedBarcode(string barcode)
		{
			if (_session?.Phase != RemoteServicePhases.AwaitingTechnician) {
				_logger?.LogInformation($"{GetType().Name}: barkod {LogMask.Credential(barcode)} zanemaren — serviser je već prijavljen.");	// može biti kartica kurira — maskiran
				return false;
			}
			return await HandleCodeConfirmed(barcode).ConfigureAwait(false);
		}

		private async Task OpenAsync(IReadOnlyList<int>? doors, bool all)
		{
			var session = _session;
			if (session == null) {
				return;
			}
			session.Touch();
			_endConfirmPending = false;
			var start = await session.StartOpenDoorsAsync(doors, all, DoorOpenSources.Screen).ConfigureAwait(false);
			this.NoticeText = start.ResultCode switch {
				AgentResultCodes.InProgress => null,
				AgentResultCodes.Busy => this["RemoteServicePage.Busy"],
				_ => start.Message,
			};
			Refresh();
		}

		// Prvi dodir pokaže vrata koja po poslednjem poznatom stanju nisu zatvorena, drugi potvrđuje kraj.
		private async Task EndAsync()
		{
			var session = _session;
			// Pomoć kuriru nema kraj na ekranu (portal ili istek roka).
			if (session == null || session.IsCourierAssist) {
				return;
			}
			session.Touch();
			if (!_endConfirmPending) {
				ShowEndPrompt(session);
				return;
			}
			// Dok se čita stanje vrata (na Serial-u sekundama) ostaje samo „Proveravam stanje vrata…", bez poziva na potvrdu.
			// Kraj počinje samo za prikazani spisak: sesija proverava verziju otvaranja pod svojim lock-om (portal je mogao da
			// otvori i završi otvaranje posle ovog dodira).
			_endConfirmPending = false;
			this.NoticeText = null;
			var (code, _) = await session.EndFromScreenAsync(_endConfirmVersion).ConfigureAwait(false);
			if (code == RemoteServiceSession.EndPromptOutdated) {
				ShowEndPrompt(session);
			}
			else if (code == AgentResultCodes.Busy) {
				this.NoticeText = this["RemoteServicePage.Busy"];
				Refresh();
			}
		}

		// Prvi dodir: vrata koja su možda otvorena i verzija otvaranja za koju potvrda važi.
		private void ShowEndPrompt(RemoteServiceSession session)
		{
			var possiblyOpen = session.DoorsPossiblyOpen(out _endConfirmVersion);
			_endConfirmPending = true;
			this.NoticeText = possiblyOpen.Count == 0
				? this["RemoteServicePage.EndPrompt"]
				: this["RemoteServicePage.EndPromptDoorsOpen"].Replace("%s", string.Join(", ", possiblyOpen));
			Refresh();
		}

		// Pomoć kuriru: šta je kurir upravo dobio. Kvar modula ima i svoju poruku (ModuleErrorText).
		private string LastOpeningTextOf(DoorOpening opening) => this[opening.Outcome switch {
			DoorOpenOutcomes.OpenConfirmed => "RemoteServicePage.Courier.Opened",
			DoorOpenOutcomes.OpenNotConfirmed or DoorOpenOutcomes.OutcomeUnknown => "RemoteServicePage.Courier.NotConfirmed",
			_ => "RemoteServicePage.Courier.NotOpened",
		}].Replace("%s", $"{opening.DoorNumber}");

		private static RemoteServiceBoxState StateOf(string outcome) => outcome switch {
			DoorOpenOutcomes.OpenConfirmed => RemoteServiceBoxState.Open,
			DoorOpenOutcomes.OpenNotConfirmed => RemoteServiceBoxState.DidNotOpen,
			DoorOpenOutcomes.ModuleUnavailable => RemoteServiceBoxState.ModuleUnavailable,
			DoorOpenOutcomes.NotStarted => RemoteServiceBoxState.NotStarted,
			_ => RemoteServiceBoxState.Unknown,
		};

		private string StatusTextOf(RemoteServiceBoxState state) => state switch {
			RemoteServiceBoxState.NotOpened => "",
			RemoteServiceBoxState.Opening => this["RemoteServicePage.Box.Opening"],
			RemoteServiceBoxState.Open => this["RemoteServicePage.Box.Open"],
			RemoteServiceBoxState.Closed => this["RemoteServicePage.Box.Closed"],
			RemoteServiceBoxState.DidNotOpen => this["RemoteServicePage.Box.DidNotOpen"],
			RemoteServiceBoxState.ModuleUnavailable => this["RemoteServicePage.Box.ModuleUnavailable"],
			RemoteServiceBoxState.NotStarted => this["RemoteServicePage.Box.NotStarted"],
			_ => this["RemoteServicePage.Box.Unknown"],
		};

		private static string Format(TimeSpan remaining)
		{
			var seconds = Math.Max(0, (int) Math.Ceiling(remaining.TotalSeconds));
			return $"{seconds / 60}:{seconds % 60:00}";
		}
	}

	/// <summary>Stanje boksa na crtežu: ishod poslednjeg otvaranja u ovoj sesiji.</summary>
	public enum RemoteServiceBoxState
	{
		/// <summary>U ovoj sesiji nije otvarano.</summary>
		NotOpened,
		Opening,
		Open,
		/// <summary>Otvorena u ovoj sesiji, a praćenje vrata ih je posle toga očitalo kao zatvorena.</summary>
		Closed,
		/// <summary>Kontroler je javio zatvorena vrata posle komande.</summary>
		DidNotOpen,
		/// <summary>Komanda je poslata, odgovor nije stigao: vrata su možda otvorena.</summary>
		Unknown,
		ModuleUnavailable,
		NotStarted,
	}

	/// <summary>
	/// Jedna pozicija na crtežu. Dimenzije su u jedinicama crteža (kao u <c>TopPos.Technician</c>); stranica ceo crtež
	/// skalira preko Viewbox-a, pa su odnosi visina S/M/L očuvani na svakom ekranu.
	/// </summary>
	public sealed class RemoteServiceBoxViewModel : Flatsoft.Common.UI.ViewModelBase
	{
		public const double ColumnWidth = 260;

		// v4: boje kao tekst (#RRGGBB); prikaz ih pretvara u četku (v2: zamrznut WPF SolidColorBrush).
		private const string __notOpened = "#EEF1F5";
		private const string __opening = "#F0D050";
		private const string __open = "#E05A5A";
		private const string __closed = "#9FD8A8";
		private const string __didNotOpen = "#F0A85C";
		private const string __unknown = "#C4CBD6";

		public RemoteServiceBoxViewModel(LayoutBox box, double x, double y, Func<int, Task> open)
		{
			this.DoorNumber = box.DoorNumber;
			this.SizeText = box.Size;
			this.X = x;
			this.Y = y;
			this.Height = box.Size switch {
				BoxSizes.S => 100,
				BoxSizes.L => 240,
				_ => 160,
			};
			this.TapCommand = AsyncCommand.Create(() => open(this.DoorNumber));
		}

		public int DoorNumber { get; }

		public string SizeText { get; }

		public string AutomationId => $"RemoteServicePage.Door.{this.DoorNumber}";

		public double X { get; }

		public double Y { get; }

		public double Width => ColumnWidth;

		public double Height { get; }

		public IAsyncCommand TapCommand { get; }

		private RemoteServiceBoxState _state = RemoteServiceBoxState.NotOpened;
		public RemoteServiceBoxState State {
			get => _state;
			private set {
				if (SetProperty(ref _state, value)) {
					OnPropertyChanged(nameof(Background));
				}
			}
		}

		private string _statusText = "";
		public string StatusText {
			get => _statusText;
			private set => SetProperty(ref _statusText, value);
		}

		public string Background => this.State switch {
			RemoteServiceBoxState.Opening => __opening,
			RemoteServiceBoxState.Open => __open,
			RemoteServiceBoxState.Closed => __closed,
			RemoteServiceBoxState.DidNotOpen => __didNotOpen,
			RemoteServiceBoxState.NotOpened => __notOpened,
			_ => __unknown,
		};

		public void SetState(RemoteServiceBoxState state, string statusText)
		{
			this.State = state;
			this.StatusText = statusText;
		}
	}

	/// <summary>Vertikala sa dugmetom iznad nje: otvara sva njena vrata, redom odozgo.</summary>
	public sealed class RemoteServiceColumnViewModel : Flatsoft.Common.UI.ViewModelBase
	{
		/// <summary>Visina trake sa dugmadima iznad vertikala, u jedinicama crteža.</summary>
		public const double HeaderHeight = 110;

		public RemoteServiceColumnViewModel(int column, double x, IReadOnlyList<int> doors, string label, string doorCountText,
											Func<IReadOnlyList<int>, Task> open)
		{
			this.Column = column;
			this.X = x;
			this.Doors = doors;
			this.Label = label;
			this.DoorCountText = doorCountText;
			this.OpenCommand = AsyncCommand.Create(() => open(this.Doors));
		}

		public int Column { get; }

		public IReadOnlyList<int> Doors { get; }

		public string AutomationId => $"RemoteServicePage.Column.{this.Column}";

		public double X { get; }

		public double Y => 0;

		public double Width => RemoteServiceBoxViewModel.ColumnWidth;

		public double Height => HeaderHeight;

		public string Label { get; }

		public string DoorCountText { get; }

		public IAsyncCommand OpenCommand { get; }
	}
}
