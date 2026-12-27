using System.Windows.Input;
using Flatsoft.Common;
using Flatsoft.Common.UI;
using Microsoft.Extensions.Logging;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.AgentCommunication;

namespace TopPos.Kiosk.ViewModels
{
	/// <summary>
	/// Status uređaja (dug pritisak na Home): da li su barkod skener i POS terminal povezani, uz verziju programa i git hash.
	/// v2 <c>Controls/DeviceStatusWindow</c>. v4: prikazuje se kao sloj preko glavnog prozora, ne kao zaseban prozor (pod
	/// cage-om drugi prozor nije pouzdan). Zato su zatvaranje i otkazivanje provera ovde (v2: u prozoru), a vlasnik čeka
	/// <see cref="Closed"/> umesto <c>ShowDialog</c>. Verzija i git hash dolaze iz <see cref="ApplicationContext"/> (v2: čitanje
	/// <c>paketomat.ver</c> i <c>App.ApplicationContext</c>).
	///
	/// v4: dugme „Održavanje“ i unos servisnog ključa (ugovor ServiceUnlock.md, 25.12.2026). Ključ proverava Agent; posle
	/// <see cref="ServiceUnlockResults.Ok"/> sloj se zatvara sa <see cref="UnlockOutcome"/>, a vlasnik pokreće servisnu sesiju.
	///
	/// v4 (27.12.2026): sloj se sam zatvara posle <see cref="IdleTimeout"/> bez dodira (v2: prozor ostaje otvoren dok ga neko
	/// ne zatvori, a kiosk je za to vreme zauzet).
	/// </summary>
	public class DeviceStatusViewModel : ViewModelBase
	{
		private readonly BarcodeScannerClient? _barcodeScannerClient;
		private readonly IPosClient? _posClient;
		private readonly string? _versionLabel;
		// Zatvaranje otkazuje provere. CTS se ne uklanja: provera može i dalje da čita token (v2 DeviceStatusWindow.OnClosed).
		private readonly CancellationTokenSource _ctsChecks = new();
		private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly ServiceUnlockCoordinator? _serviceUnlock;
		private CancellationTokenSource? _ctsUnlock;
		// Zatvaranje unosa ili sloja i prihvatanje ishoda Ok se isključuju (UI nit i nastavak pokušaja): pobeđuje prvi.
		private readonly Lock _unlockGate = new();
		private bool _isUnlockEntryActive;
		private bool _isUnlockChecking;
		// Pokušaj je u toku dok se njegov ishod ne obradi: promena dostupnosti tada ne zatvara unos (ishod nosi svoju poruku).
		private volatile bool _submitInFlight;
		private bool _canStartMaintenance;
		private string? _maintenanceInfo;
		private string? _unlockMessage;
		private long _lastActivityTicks = Environment.TickCount64;

		private string? _currentTime;
		private string? _appVersion;
		private bool _isBarcodeScannerChecking;
		private bool _isPosTerminalChecking;
		private string? _barcodeScannerStatus;
		private string? _posTerminalStatus;

		public DeviceStatusViewModel(BarcodeScannerClient? barcodeScannerClient,
									IPosClient? posClient,
									ApplicationContext? applicationContext,
									LanguageManager languageManager,
									ILogger? logger,
									ServiceUnlockCoordinator? serviceUnlock = null)
			: base(languageManager, logger)
		{
			_barcodeScannerClient = barcodeScannerClient;
			_posClient = posClient;
			_versionLabel = applicationContext?.VersionLabel;
			this.BuildId = applicationContext?.GitHash ?? string.Empty;
			this.CloseCommand = new RelayCommand(_ => Close());
			_serviceUnlock = serviceUnlock;
			this.UnlockKeypad = new NumericKeypadViewModel(languageManager, "DeviceStatus.Unlock.Placeholder") {
				// Ne otkriva dužinu ključa (8): potvrda od 4 cifre, unos do 12; svaki takav unos proverava Agent.
				MinimumCodeLength = ServiceUnlockLimits.MinCodeLength,
				MaximumCodeLength = ServiceUnlockLimits.MaxCodeLength,
				HandleCodeConfirmed = SubmitUnlockAsync,
			};
			this.MaintenanceCommand = new RelayCommand(_ => OpenUnlockEntry());
			this.CancelUnlockCommand = new RelayCommand(_ => CloseUnlockEntry(message: null));
			if (serviceUnlock != null) {
				serviceUnlock.AvailabilityChanged += OnAvailabilityChanged;
				RefreshAvailability();
			}
		}

		/// <summary>Kiosk podržava servisni ključ (kanal ka Agentu postoji).</summary>
		public bool IsMaintenanceVisible => _serviceUnlock != null;

		/// <summary>„Održavanje“ je dostupno: Agent javlja da može da proverava, bez pauze i bez otvorenog unosa.</summary>
		public bool CanStartMaintenance {
			get => _canStartMaintenance;
			private set => SetProperty(ref _canStartMaintenance, value);
		}

		/// <summary>Razlog kad dugme nije dostupno zbog pauze („do hh:mm“); inače null.</summary>
		public string? MaintenanceInfo {
			get => _maintenanceInfo;
			private set => SetProperty(ref _maintenanceInfo, value);
		}

		/// <summary>Unos ključa je otvoren (umesto spiska uređaja).</summary>
		public bool IsUnlockEntryActive {
			get => _isUnlockEntryActive;
			private set {
				if (SetProperty(ref _isUnlockEntryActive, value)) {
					OnPropertyChanged(nameof(IsDeviceListVisible));
				}
			}
		}

		public bool IsDeviceListVisible => !_isUnlockEntryActive;

		/// <summary>Ključ je poslat Agentu i čeka se ishod; tastatura je zaključana.</summary>
		public bool IsUnlockChecking {
			get => _isUnlockChecking;
			private set {
				if (SetProperty(ref _isUnlockChecking, value)) {
					OnPropertyChanged(nameof(CanEditUnlockCode));
				}
			}
		}

		public bool CanEditUnlockCode => !_isUnlockChecking;

		/// <summary>Poruka ishoda na unosu ili na spisku uređaja („Pogrešan ključ“, „Provera trenutno nije moguća“).</summary>
		public string? UnlockMessage {
			get => _unlockMessage;
			private set => SetProperty(ref _unlockMessage, value);
		}

		public NumericKeypadViewModel UnlockKeypad { get; }

		/// <summary>Dugme „Održavanje“.</summary>
		public ICommand MaintenanceCommand { get; }

		/// <summary>Dugme „Nazad“ na unosu ključa.</summary>
		public ICommand CancelUnlockCommand { get; }

		/// <summary>Ishod <see cref="ServiceUnlockResults.Ok"/> sa kojim je sloj zatvoren; vlasnik pokreće sesiju i javlja ishod.</summary>
		public ServiceUnlockOutcome? UnlockOutcome { get; private set; }

		private void OnAvailabilityChanged() => RefreshAvailability();

		private void RefreshAvailability()
		{
			if (_serviceUnlock == null) {
				return;
			}
			var availability = _serviceUnlock.Availability;
			this.CanStartMaintenance = availability.Available && !_isUnlockEntryActive;
			this.MaintenanceInfo = availability.CooldownUntilUtc is { } until
				? this["DeviceStatus.Unlock.Cooldown"].Replace("%s", until.ToLocalTime().ToString("HH:mm"))
				: null;
			// Agent je u međuvremenu javio da provera nije moguća: otvoren unos bez pokušaja se zatvara.
			if (_isUnlockEntryActive && !_submitInFlight && !availability.Available) {
				CloseUnlockEntry(availability.CooldownUntilUtc != null ? null : this["DeviceStatus.Unlock.Unavailable"]);
			}
		}

		private void OpenUnlockEntry()
		{
			if (_serviceUnlock == null || !_serviceUnlock.Availability.Available) {
				return;
			}
			_logger?.LogInformation($"{nameof(DeviceStatusViewModel)}: otvoren unos servisnog ključa.");
			_ctsUnlock = new CancellationTokenSource();
			this.UnlockKeypad.Clear();
			this.UnlockMessage = null;
			this.IsUnlockEntryActive = true;
			RefreshAvailability();
		}

		// Zatvara unos (i pokušaj koji čeka); poruka ostaje na spisku uređaja.
		private void CloseUnlockEntry(string? message)
		{
			lock (_unlockGate) {
				if (this.UnlockOutcome != null) {
					return;     // Ok je već prihvaćen: sloj se zatvara i sesija počinje
				}
				_ctsUnlock?.Cancel();
				_ctsUnlock = null;
			}
			this.UnlockKeypad.Clear();
			this.UnlockMessage = message;
			this.IsUnlockEntryActive = false;
			RefreshAvailability();
		}

		private async ValueTask<bool> SubmitUnlockAsync(string code)
		{
			if (_serviceUnlock == null || _isUnlockChecking || code.Length is < ServiceUnlockLimits.MinCodeLength or > ServiceUnlockLimits.MaxCodeLength || _ctsUnlock is not { } cts) {
				return false;
			}
			_submitInFlight = true;
			try {
				return await SubmitUnlockCoreAsync(code, cts).ConfigureAwait(false);
			}
			finally {
				Touch();	// rok neaktivnosti kreće od ishoda, ne od poslednjeg dodira pre provere (pre skidanja oznake)
				_submitInFlight = false;
			}
		}

		private async ValueTask<bool> SubmitUnlockCoreAsync(string code, CancellationTokenSource cts)
		{
			this.IsUnlockChecking = true;
			this.UnlockMessage = this["DeviceStatus.Unlock.Checking"];
			ServiceUnlockOutcome outcome;
			try {
				outcome = await _serviceUnlock!.SubmitAsync(code, cts.Token).ConfigureAwait(false);
			}
			finally {
				this.IsUnlockChecking = false;
			}
			switch (outcome.Result) {
				case ServiceUnlockResults.Ok:
					bool accepted;
					lock (_unlockGate) {
						accepted = !cts.IsCancellationRequested && !_closed.Task.IsCompleted;
						if (accepted) {
							this.UnlockOutcome = outcome;
						}
					}
					if (!accepted) {
						outcome.Decline(new(AgentResultCodes.NotReady, "Unos ključa je zatvoren; servisna sesija nije počela."));
						return false;
					}
					Close();
					return true;
				case ServiceUnlockResults.Wrong when outcome.CooldownUntilUtc == null:
					this.UnlockKeypad.Clear();
					this.UnlockMessage = this["DeviceStatus.Unlock.Wrong"];
					return false;
				case ServiceUnlockResults.Wrong:
				case ServiceUnlockResults.Cooldown:
					CloseUnlockEntry(this["DeviceStatus.Unlock.TooMany"]);
					return false;
				case ServiceUnlockOutcome.Closed:
					return false;
				default:
					CloseUnlockEntry(this["DeviceStatus.Unlock.Unavailable"]);
					return false;
			}
		}

		/// <summary>Pauza pre provere (v2: 2 s), da se vidi da provera traje; testovi je skraćuju.</summary>
		public TimeSpan CheckDelay { get; init; } = TimeSpan.FromSeconds(2);

		/// <summary>Ukupan rok jedne provere (v4, kao startna provera u <c>KioskHost</c>); istek znači „Nije povezan“.</summary>
		public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromSeconds(10);

		/// <summary>
		/// Zatvaranje posle neaktivnosti (korisnik 27.12.2026: 60 s, dovoljno za proveru uređaja); rok počinje od otvaranja i
		/// produžava ga svaki dodir (<see cref="Touch"/>). Dok Agent proverava ključ sloj se ne zatvara. Testovi ga skraćuju;
		/// <see cref="Timeout.InfiniteTimeSpan"/> ga isključuje.
		/// </summary>
		public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

		/// <summary>Dodir u sloju (prikaz, tunnel PointerPressed): rok neaktivnosti počinje iznova.</summary>
		public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);

		public string? CurrentTime
		{
			get => _currentTime;
			private set => SetProperty(ref _currentTime, value);
		}

		public string? AppVersion
		{
			get => _appVersion;
			private set => SetProperty(ref _appVersion, value);
		}

		public string BuildId { get; }

		public bool IsBarcodeScannerChecking
		{
			get => _isBarcodeScannerChecking;
			private set => SetProperty(ref _isBarcodeScannerChecking, value);
		}

		public bool IsPosTerminalChecking
		{
			get => _isPosTerminalChecking;
			private set => SetProperty(ref _isPosTerminalChecking, value);
		}

		public string? BarcodeScannerStatus
		{
			get => _barcodeScannerStatus;
			private set => SetProperty(ref _barcodeScannerStatus, value);
		}

		public string? PosTerminalStatus
		{
			get => _posTerminalStatus;
			private set => SetProperty(ref _posTerminalStatus, value);
		}

		/// <summary>Dugme „Zatvori“.</summary>
		public ICommand CloseCommand { get; }

		/// <summary>Završava se kad se sloj zatvori (v2: povratak iz <c>ShowDialog</c>).</summary>
		public Task Closed => _closed.Task;

		/// <summary>Zatvaranje (dugme ili gašenje programa): otkazuje provere koje još rade. Idempotentno.</summary>
		public void Close()
		{
			if (_serviceUnlock != null) {
				_serviceUnlock.AvailabilityChanged -= OnAvailabilityChanged;
			}
			// Unos koji čeka ishod se zatvara (pokušaj bez dejstva), osim kad se sloj zatvara baš zbog ishoda Ok. Sloj je zatvoren
			// (Closed) pod istim lock-om, pa kasniji Ok vidi zatvaranje i odbija se.
			lock (_unlockGate) {
				if (this.UnlockOutcome == null) {
					_ctsUnlock?.Cancel();
				}
				_closed.TrySetResult();
			}
			_ctsChecks.Cancel();
			StopTrackingLanguage();
			this.UnlockKeypad.Detach();
		}

		/// <summary>Pokreće provere skenera i POS-a; vraćeni Task se završava kad se obe završe ili otkažu.</summary>
		public Task Initialize()
		{
			CurrentTime = DateTime.Now.ToString("yy-MM-dd HH:mm:ss");
			AppVersion = FormatAppVersion(_versionLabel);
			Touch();
			// Nije deo vraćenog posla: koordinator čeka samo provere, a ovo se završava zatvaranjem sloja.
			_ = CloseWhenIdleAsync(_ctsChecks.Token);

			return CheckDeviceStatusesAsync();
		}

		private async Task CloseWhenIdleAsync(CancellationToken closeToken)
		{
			if (IdleTimeout == Timeout.InfiniteTimeSpan) {
				return;
			}
			try {
				while (true) {
					var remaining = IdleTimeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks));
					if (remaining <= TimeSpan.Zero) {
						if (!_submitInFlight) {
							break;
						}
						remaining = TimeSpan.FromSeconds(1);	// ishod ključa stiže najkasnije za 5 s, pa Touch
					}
					await Task.Delay(remaining, closeToken).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException) {
				return;		// sloj je već zatvoren
			}
			_logger?.LogInformation($"{nameof(DeviceStatusViewModel)}: zatvoren posle {IdleTimeout.TotalSeconds} s bez dodira.");
			UiThread.Raise(Close);
		}

		/// <summary>v2 ReadAppVersion: sadržaj <c>paketomat.ver</c> skraćen na 15 znakova, „N/A“ kad fajla nema.</summary>
		private static string FormatAppVersion(string? versionLabel)
		{
			if (versionLabel == null) {
				return "N/A";
			}
			return versionLabel.Length > 15 ? versionLabel[..15] : versionLabel;
		}

		private async Task CheckDeviceStatusesAsync()
		{
			var barcodeScannerTask = CheckPresenceAsync("Barcode scanner", _barcodeScannerClient == null ? null : _barcodeScannerClient.CheckPresence,
														checking => IsBarcodeScannerChecking = checking, status => BarcodeScannerStatus = status);
			var posTerminalTask = CheckPresenceAsync("POS terminal", _posClient == null ? null : _posClient.CheckPresence,
													checking => IsPosTerminalChecking = checking, status => PosTerminalStatus = status);

			await Task.WhenAll(barcodeScannerTask, posTerminalTask);
		}

		/// <summary>
		/// Provera jednog uređaja (v2: ista za skener i POS). v4: ukupan rok <see cref="CheckTimeout"/> kao startna provera
		/// (<c>KioskHost</c>); istek roka i greška znače „Nije povezan“. Posle zatvaranja se ishod ne prikazuje. Vraćeni Task se
		/// završava tek kad se pristup uređaju stvarno završi, i kad ishod više ne čeka (provera koja ne poštuje otkazivanje):
		/// koordinator do tada drži kiosk zauzetim.
		/// </summary>
		private async Task CheckPresenceAsync(string device, Func<CancellationToken, Task<bool>>? checkPresence,
											Action<bool> setChecking, Action<string?> setStatus)
		{
			var closeToken = _ctsChecks.Token;
			var present = false;
			Task<bool>? check = null;
			try {
				setChecking(true);
				setStatus(null);

				await Task.Delay(CheckDelay, closeToken);

				if (checkPresence != null) {
					// CTS se ne uklanja: provera može i dalje da čita token.
					var ctsCheck = CancellationTokenSource.CreateLinkedTokenSource(closeToken);
					ctsCheck.CancelAfter(CheckTimeout);
					check = Task.Run(() => checkPresence(ctsCheck.Token));
					present = await check.WaitAsync(CheckTimeout, closeToken);
				}
			}
			catch (TimeoutException) {
				_logger?.LogWarning($"{device} status check timed out after {CheckTimeout.TotalSeconds} s.");
			}
			catch (OperationCanceledException) when (!closeToken.IsCancellationRequested) {
				_logger?.LogWarning($"{device} status check timed out after {CheckTimeout.TotalSeconds} s.");
			}
			catch (OperationCanceledException) {
				_logger?.LogInformation($"{device} status check was cancelled.");
			}
			catch (Exception ex) {
				_logger?.LogWarning($"{device} status check failed: {ex.Message}");
			}
			finally {
				if (!closeToken.IsCancellationRequested) {
					setStatus(present ? this["DeviceStatus.Connected"] : this["DeviceStatus.Disconnected"]);
				}
				setChecking(false);
			}

			if (check is { IsCompleted: false }) {
				_logger?.LogWarning($"{device} status check still accessing the device; the kiosk stays busy until it returns.");
				try {
					await check;
				}
				catch (Exception ex) {
					_logger?.LogInformation($"{device} status check ended: {ex.Message}");
				}
				_logger?.LogInformation($"{device} status check returned.");
			}
		}
	}
}