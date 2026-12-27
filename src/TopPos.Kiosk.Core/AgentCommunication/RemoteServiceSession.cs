using System.Text.Json;
using Microsoft.Extensions.Logging;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.Workflow;
using TopPos.LockController;

namespace TopPos.Kiosk.AgentCommunication
{
	/// <summary>
	/// Podešavanja jedne servisne sesije; proverene ulaze daje handler <see cref="AgentCommands.BeginRemoteService"/> ili
	/// <see cref="AgentCommands.BeginCourierAssist"/>.
	/// </summary>
	public sealed record RemoteServiceSessionOptions
	{
		/// <summary><see cref="AgentRequest.RequestId"/> početne komande.</summary>
		public required string SessionId { get; init; }

		/// <summary><see cref="RemoteServiceKinds"/>: određuje početnu komandu u dnevniku, pravila otvaranja i prikaz.</summary>
		public string Kind { get; init; } = RemoteServiceKinds.RemoteService;

		public required string PresenceCode { get; init; }

		/// <summary>Rok neaktivnosti posle prijave servisera.</summary>
		public required TimeSpan IdleTimeout { get; init; }

		public required int LockerBoxCount { get; init; }

		/// <summary>Raspored za crtež, bez vrata kojih na kiosku nema.</summary>
		public IReadOnlyList<LayoutBox> Layout { get; init; } = [];

		public IReadOnlyList<int> IgnoredDoors { get; init; } = [];

		public IReadOnlyList<int> UnavailableModulesAtStart { get; init; } = [];

		/// <summary>Obavezan razmak između dve komande kontroleru: 2,5 s na serijskoj magistrali, nula za NCU (razmak pravi klijent).</summary>
		public TimeSpan CommandGap { get; init; }

		public TimeSpan? ReceiveTimeout { get; init; }

		/// <summary>Otisak zahteva <see cref="AgentCommands.BeginRemoteService"/>, za ponovljen <see cref="AgentRequest.RequestId"/>.</summary>
		public string Fingerprint { get; init; } = "";

		/// <summary>Koliko često sesija sama proverava rokove (prijava, neaktivnost); <c>null</c> = samo kroz <see cref="RemoteServiceSession.CheckDeadlinesAsync"/>.</summary>
		public TimeSpan? DeadlineCheckInterval { get; init; }

		/// <summary>Stanje vrata iz poslednjeg kruga DoorWatcher-a (početak <see cref="RemoteServiceResult.DoorStates"/>); <c>null</c> = nema očitavanja.</summary>
		public DoorStatesSnapshot? DoorStatesBaseline { get; init; }

		/// <summary>
		/// Najmanji razmak dva čitanja istog modula pri praćenju vrata (<see cref="RemoteServiceSession.StartDoorScan"/>);
		/// <c>null</c> = vrata se ne prate, stanje dolazi samo sa početka, iz otvaranja i sa kraja.
		/// </summary>
		public TimeSpan? DoorScanInterval { get; init; }

		/// <summary>Servisna vrata (<c>Locker.ServiceDoorNumber</c>): pomoć kuriru ih ne otvara; 0 = nema ih.</summary>
		public int ServiceDoorNumber { get; init; }

		/// <summary>Samo za <see cref="RemoteServiceKinds.LocalService"/>: pokušaj servisnog ključa koji je pokrenuo sesiju.</summary>
		public string? UnlockAttemptId { get; init; }

		/// <summary>
		/// Samo za <see cref="RemoteServiceKinds.LocalService"/>: poziva se u guard-u ulaska u workflow; false = rok za početak je
		/// istekao (Agent je dobio neuspeh), pa sesija ne počinje. Bez njega sesija uvek sme da počne.
		/// </summary>
		public Func<bool>? TryCommitStart { get; init; }

		/// <summary>
		/// Razmaci ponavljanja upisa sesije koji nije uspeo, dok sesija traje (poslednji se ponavlja). Agent do uspešnog upisa
		/// vidi poslednje stanje koje je na disku.
		/// </summary>
		public IReadOnlyList<TimeSpan> SaveRetryDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

		/// <summary>Ponavljanja upisa kraja sesije; posle njih kraj ide dalje i bez upisa (kiosk ne sme da ostane u servisu).</summary>
		public IReadOnlyList<TimeSpan> EndSaveRetryDelays { get; init; } = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];
	}

	/// <summary>Ishod unosa koda prisustva.</summary>
	public enum PresenceCodeResult
	{
		Accepted,
		/// <summary>Pogrešan kod; ostalo je još pokušaja (<see cref="RemoteServiceSession.RemainingAuthAttempts"/>).</summary>
		Rejected,
		/// <summary>Pogrešan kod iz poslednjeg pokušaja: sesija je završena kao <see cref="RemoteServiceEndModes.AuthFailed"/>.</summary>
		Failed,
		/// <summary>Sesija ne čeka prijavu (serviser je već prijavljen, ili je sesija završena).</summary>
		NotAwaiting,
	}

	/// <summary>
	/// Odgovor na zahtev za otvaranje: <see cref="AgentResultCodes.InProgress"/> (otvaranje teče, <see cref="Completion"/> se
	/// završava kad sva vrata imaju ishod) ili odbijanje (<see cref="AgentResultCodes.Busy"/>,
	/// <see cref="AgentResultCodes.TechnicianNotPresent"/>, <see cref="AgentResultCodes.NoServiceSession"/>,
	/// <see cref="AgentResultCodes.InvalidDoor"/>, a u pomoći kuriru i <see cref="AgentResultCodes.InvalidRequest"/>).
	/// </summary>
	public sealed record OpenDoorsStart(string ResultCode, string? Message, Task? Completion = null);

	/// <summary>
	/// Servisna sesija Agenta (RemoteService): serviser pred paketomatom otvara vrata iz portala ili sa ekrana kioska
	/// (doc/notes/Info/Ugovor pipe komandi/RemoteService.md, „Odgovor kioska").
	///
	/// Faze: <see cref="RemoteServicePhases.AwaitingTechnician"/> (prijava kodom: <see cref="RemoteServiceLimits.MaxAuthAttempts"/>
	/// pokušaja u <see cref="RemoteServiceLimits.AuthTimeoutSeconds"/> s) → <see cref="RemoteServicePhases.Active"/> →
	/// <see cref="RemoteServicePhases.Ended"/>. U sesiji teče najviše jedno otvaranje; vrata idu jedna po jedna, sa najviše
	/// jednim slanjem komande (<see cref="ILockControllerClient.OpenDoorOnce"/>), bez poslovnih potvrda i bez prijave greške
	/// vrata serveru.
	///
	/// Dnevnik: sesija je zapis <see cref="AgentCommands.BeginRemoteService"/> sa <see cref="RemoteServiceResult"/>, a svako
	/// otvaranje iz portala i svoj zapis <see cref="AgentCommands.OpenDoors"/>. Namera se upisuje pre poziva kontrolera
	/// (otvaranje sa ishodom <see cref="DoorOpenOutcomes.OutcomeUnknown"/>, još van <see cref="RemoteServiceResult.LastSequence"/>):
	/// bez upisane namere vrata se ne otvaraju (<see cref="DoorOpenOutcomes.NotStarted"/>), a pad posle slanja ostavlja tačan
	/// ishod (<see cref="RecoverSessionRecord"/>). Svaki upis koji Agent vidi dobija redni broj, a vidljiv upis se više ne menja.
	///
	/// Vrsta sesije (<see cref="RemoteServiceKinds"/>): pomoć kuriru (<see cref="RemoteServiceKinds.CourierAssist"/>) je ista
	/// sesija, sa zapisom <see cref="AgentCommands.BeginCourierAssist"/> u dnevniku i užim otvaranjem: samo iz portala, tačno
	/// jedna vrata (<see cref="StartOpenDoorsAsync"/>).
	///
	/// Stanje vrata (<see cref="RemoteServiceResult.DoorStates"/>, doc/notes/Info/Ugovor pipe komandi/DoorStates.md): upis samo
	/// pri promeni, u istom nizu rednih brojeva. Sesija prati vrata čije stanje zna: početno stanje iz DoorWatcher-a (upisuju se
	/// samo vrata koja nisu zatvorena) i vrata otvarana u sesiji. Vrata koja nisu zatvorena se čitaju (<see cref="StartDoorScan"/>,
	/// modul po modul, najviše jedno čitanje u toku) dok čitanje ne pokaže zatvoreno; otvaranje ima prednost.
	///
	/// Nema WPF zavisnosti; vreme, kontroler i čekanje razmaka se ubrizgavaju. Bezbedno za pozive iz više niti.
	/// </summary>
	public sealed class RemoteServiceSession : IDisposable
	{

		private readonly RemoteServiceSessionOptions _options;
		private readonly ILockControllerClient _controller;
		private readonly AgentOperationJournal _journal;
		private readonly KioskStatusSource? _status;
		private readonly ILogger? _logger;
		private readonly TimeProvider _timeProvider;
		private readonly Func<Task>? _pauseDoorWatcher;
		private readonly Func<TimeSpan, Task> _delay;
		private readonly Action<RemoteServiceSession>? _onEnded;
		private readonly Action<int>? _invalidateDoorWatcher;

		private readonly Lock _lock = new();
		// Zapis sesije se pravi i predaje dnevniku pod istim gate-om, pa dnevnik uvek dobije najnovije stanje poslednje.
		private readonly SemaphoreSlim _saveGate = new(1, 1);

		private readonly DateTimeOffset _startedAt;
		private string _phase = RemoteServicePhases.AwaitingTechnician;
		private string? _endMode;
		// Ishod završnog zapisa kad nije Completed (početak koji workflow nije prihvatio, AbortStartAsync) i ishod kad taj
		// zapis nije upisan na disk.
		private (string ResultCode, string Message)? _endOutcome;
		private (string ResultCode, string Message)? _endOutcomeIfNotSaved;
		private bool _endSaved;
		private DateTimeOffset? _authenticatedAt;
		private DateTimeOffset? _acceptedAt;   // workflow je prihvatio sesiju: od tada teku rokovi
		// Rezultat iz poslednjeg zapisa koji je stigao na disk: to Agent vidi dok sesija traje (posle pada ne sme da vidi drugo).
		private RemoteServiceResult? _persisted;
		private bool _saveFailed;    // poslednji upis nije uspeo: disk zaostaje za memorijom
		private bool _retryingSave;
		private bool _activated;         // MarkWorkflowEnteredAsync: rokovi teku
		private bool _startConfirmed;    // na disku je zapis bez oznake nepotvrđenog početka
		private bool _startAborted;      // početak nije uspeo (workflow ga nije prihvatio ili potvrda nije upisana)
		private bool _endSettled;        // kraj je upisan (ili su ponavljanja iscrpljena) i objavljen
		private readonly List<OpenDoorsRun> _unsavedRuns = [];   // otvaranja iz portala čiji završni zapis nije na disku
		// Završni zapisi otvaranja idu jedan po jedan: ponavljanje ne sme da prepiše ishod koji je kraj sesije već zaključio.
		private readonly SemaphoreSlim _runSaveGate = new(1, 1);
		private DateTimeOffset? _endedAt;
		private int _failedAuthAttempts;
		private List<int>? _doorsNotClosed;
		private readonly List<DoorOpening> _openings = [];
		private readonly List<ModuleError> _moduleErrors = [];
		private readonly Dictionary<int, string> _lastOutcomeByDoor = [];
		private DoorOpening? _lastOpening;  // poslednje otvaranje sa ishodom (prikaz pomoći kuriru)
		// Vrata koja su po poslednjem fizičkom ishodu možda otvorena; ishod bez slanja ne menja stanje vrata.
		private readonly HashSet<int> _possiblyOpen = [];
		private readonly SortedSet<int> _failedModules = [];
		private readonly Dictionary<string, OpenDoorsRun> _runs = new(StringComparer.Ordinal);
		private int _sequence;              // poslednji dodeljen redni broj
		private int _lastVisibleSequence;   // poslednji završen upis (RemoteServiceResult.LastSequence)
		private OpenDoorsRun? _currentRun;
		private int _openingVersion;        // broj započetih otvaranja; potvrda kraja važi samo za spisak iz iste verzije
		private int? _doorInProgress;
		private TaskCompletionSource<RemoteServiceResult>? _ended;
		private DateTimeOffset _idleDeadline;
		private long _lastCommandFinished;  // TimeProvider timestamp; 0 = sesija još nije poslala komandu
		private ITimer? _deadlineTimer;

		// Modul koji ne odgovara čita se ređe dok traje praćenje vrata.
		private static readonly TimeSpan __failedModuleScanInterval = TimeSpan.FromSeconds(30);
		// Jedna komanda kontroleru u isto vreme: otvaranje (po vratima), čitanje u praćenju i čitanje na kraju. Upis koji nastaje
		// iz komande ide pod istim gate-om, pa namera otvaranja (redni broj bez ishoda) nikad ne postaje vidljiva preko tuđeg upisa.
		private readonly SemaphoreSlim _controllerGate = new(1, 1);
		private readonly DateTimeOffset? _doorStatesBaselineAt;
		private readonly List<DoorStateChange> _doorStates = [];
		// Poslednje poznato stanje vrata (početno ili upisano); vrata kojih ovde nema se ne upisuju.
		private readonly Dictionary<int, string> _doorState = [];
		// Vrata koja praćenje čita: otvarana u sesiji i ona koja na početku nisu bila zatvorena, dok čitanje ne pokaže zatvoreno.
		// Druga vrata istog modula dobijaju upis pri promeni, ali ne produžavaju čitanje.
		private readonly HashSet<int> _scanDoors = [];
		// Moduli koji pri poslednjoj komandi nisu odgovorili: greška modula se u praćenju upisuje samo pri prelasku u kvar.
		private readonly HashSet<int> _modulesDown = [];
		private readonly Dictionary<int, long> _moduleScannedAt = [];  // TimeProvider timestamp poslednjeg čitanja u praćenju
		private TaskCompletionSource _scanWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private bool _scanStarted;
		private bool _disposed;

		private sealed class OpenDoorsRun(string? requestId, string source, IReadOnlyList<int> doors)
		{
			public string? RequestId { get; } = requestId;
			public string Source { get; } = source;
			public IReadOnlyList<int> Doors { get; } = doors;
			public List<DoorOpening> Openings { get; } = [];
			public bool Finished { get; set; }
			public bool FinalSaved { get; set; }    // završni zapis komande je na disku
			public bool FinalUnknown { get; set; }  // kraj sesije ga je zaključio kao OutcomeUnknown (disk ga nema)
			public DateTimeOffset CreatedUtc { get; set; }
			public string Fingerprint { get; set; } = "";
		}

		/// <param name="pauseDoorWatcher">Pre svake komande: čeka da se završi provera DoorWatcher-a koja je bila u toku.</param>
		/// <param name="delay">Čekanje razmaka magistrale; podrazumevano <see cref="Task.Delay(TimeSpan, TimeProvider)"/>.</param>
		/// <param name="onEnded">Posle kraja sesije (upisan kraj, status bez operacije): vraćanje workflow-a na Start.</param>
		/// <param name="invalidateDoorWatcher">Posle poslate komande otvaranja: stanje vrata u DoorWatcher-u je nepoznato (snimak za
		/// sledeću sesiju ne sme ostati „zatvoreno").</param>
		public RemoteServiceSession(RemoteServiceSessionOptions options,
									ILockControllerClient controller,
									AgentOperationJournal journal,
									KioskStatusSource? status,
									ILogger? logger,
									TimeProvider? timeProvider = null,
									Func<Task>? pauseDoorWatcher = null,
									Func<TimeSpan, Task>? delay = null,
									Action<RemoteServiceSession>? onEnded = null,
									Action<int>? invalidateDoorWatcher = null)
		{
			_options = options;
			_controller = controller;
			_journal = journal;
			_status = status;
			_logger = logger;
			_timeProvider = timeProvider ?? TimeProvider.System;
			_pauseDoorWatcher = pauseDoorWatcher;
			_delay = delay ?? (d => Task.Delay(d, _timeProvider));
			_onEnded = onEnded;
			_invalidateDoorWatcher = invalidateDoorWatcher;
			_startedAt = _timeProvider.GetUtcNow();
			if (options.Kind == RemoteServiceKinds.LocalService) {
				// Serviser se prijavio servisnim ključem pre početka: nema koda prisutnosti, sesija je odmah aktivna.
				_phase = RemoteServicePhases.Active;
				_authenticatedAt = _startedAt;
				_idleDeadline = _startedAt + options.IdleTimeout;
			}
			_modulesDown.UnionWith(options.UnavailableModulesAtStart);
			if (options.DoorStatesBaseline is { } baseline) {
				// Početno stanje bez čitanja: zatvorena vrata se samo pamte, ostala dobijaju upis sa vremenom tog kruga.
				_doorStatesBaselineAt = baseline.ReadAtUtc;
				foreach (var (door, isOpen) in baseline.IsOpenByDoor.Where(d => d.Key >= 1 && d.Key <= options.LockerBoxCount).OrderBy(d => d.Key)) {
					RecordDoorState(door, StateOf(isOpen), baseline.ReadAtUtc, track: true, initial: true);
				}
			}
		}

		public string SessionId => _options.SessionId;

		/// <summary><see cref="RemoteServiceKinds"/>; ujedno <see cref="KioskStatus.Activity"/> dok sesija traje.</summary>
		public string Kind => _options.Kind;

		public bool IsCourierAssist => _options.Kind == RemoteServiceKinds.CourierAssist;

		/// <summary>Sesija otključana servisnim ključem (<see cref="RemoteServiceKinds.LocalService"/>).</summary>
		public bool IsLocalService => _options.Kind == RemoteServiceKinds.LocalService;

		/// <summary>
		/// Guard ulaska u workflow (<see cref="RemoteServiceSessionOptions.TryCommitStart"/>, bez njega true): tačka bez povratka.
		/// Od true sesija je u workflow-u (<see cref="IsWorkflowEntered"/>), i pre nego što vlasnik pozove
		/// <see cref="MarkWorkflowEnteredAsync"/> (ekran je možda već prikazan).
		/// </summary>
		public bool TryCommitStart()
		{
			if (_options.TryCommitStart is { } commit && !commit()) {
				IsStartDeclined = true;
				return false;
			}
			lock (_lock) {
				_workflowEntered = true;
			}
			return true;
		}

		/// <summary>Ulazak u workflow je odbijen jer je rok za početak istekao (<see cref="TryCommitStart"/>).</summary>
		public bool IsStartDeclined { get; private set; }

		private volatile bool _workflowEntered;
		/// <summary>
		/// Workflow je prihvatio sesiju (<see cref="TryCommitStart"/> ili <see cref="MarkWorkflowEnteredAsync"/>). Sesija na ključ
		/// je aktivna od početka, pa portal sme da otvara vrata tek posle ovoga (kod ostalih vrsta to čuva prijava kodom).
		/// </summary>
		public bool IsWorkflowEntered => _workflowEntered;

		/// <summary>
		/// Prihvatanje sesije je upisano na disk: tek tada Agent dobija rezultat sesije (posle pada ne sme da ga dobije drugačiji).
		/// </summary>
		public bool IsStartConfirmed {
			get { lock (_lock) { return _startConfirmed; } }
		}

		/// <summary>
		/// Kraj je upisan (ili su ponavljanja upisa iscrpljena) i objavljen. Do tada Agent vidi poslednje upisano stanje sesije.
		/// </summary>
		public bool IsEndSettled {
			get { lock (_lock) { return _endSettled; } }
		}

		/// <summary>
		/// Poziva vlasnik sesije kad je workflow ušao u servisno stanje: od tada teku rokovi (prijava, neaktivnost), a zapis u
		/// dnevniku gubi oznaku nepotvrđenog početka (<see cref="AgentOperationRecord.StartPending"/>). Upis se ponavlja kao upis
		/// kraja (<see cref="RemoteServiceSessionOptions.EndSaveRetryDelays"/>); false = prihvatanje nije na disku, pa vlasnik
		/// završava sesiju kao neuspeo početak (<see cref="FailStartAsync"/>). Sesija koja se već završava (kraj sa ekrana pre
		/// potvrde) čeka svoj kraj: potvrdu tada nosi upis kraja.
		/// </summary>
		public async Task<bool> MarkWorkflowEnteredAsync()
		{
			Task<RemoteServiceResult>? ending = null;
			lock (_lock) {
				_workflowEntered = true;
				if (_activated) {
					return true;
				}
				_activated = true;
				ending = _ended?.Task;
			}
			if (ending != null) {
				await ending.ConfigureAwait(false);
				return await DecideStartAsync().ConfigureAwait(false);
			}
			lock (_lock) {
				var now = _timeProvider.GetUtcNow();
				_acceptedAt = now;
				if (_phase == RemoteServicePhases.Active) {
					// Sesija na ključ: rok neaktivnosti ne troši vreme čekanja na workflow.
					var deadline = now + _options.IdleTimeout;
					if (deadline > _idleDeadline) {
						_idleDeadline = deadline;
					}
				}
				if (_options.DeadlineCheckInterval is { } interval && !_disposed) {
					_deadlineTimer = _timeProvider.CreateTimer(_ => _ = CheckDeadlinesSafeAsync(), null, interval, interval);
				}
			}
			bool saved = await SaveSessionAsync().ConfigureAwait(false);
			foreach (var delay in _options.EndSaveRetryDelays) {
				if (saved || IsStartConfirmed) {
					break;
				}
				await Task.Delay(delay, _timeProvider).ConfigureAwait(false);
				saved = await SaveSessionAsync().ConfigureAwait(false);
			}
			bool confirmed = await DecideStartAsync().ConfigureAwait(false);
			if (confirmed) {
				PublishPersisted();
			}
			Changed?.Invoke();
			return confirmed;
		}

		// Jedna odluka o početku, dok nijedan upis nije u toku: potvrđen (bilo koji upis bez oznake je stigao na disk, npr. i
		// prijava kodom) ili nije počela. „Nije počela" se posle ne menja: kasniji upisi nose oznaku, a kraj ishod InternalError.
		private async Task<bool> DecideStartAsync()
		{
			await _saveGate.WaitAsync().ConfigureAwait(false);
			try {
				lock (_lock) {
					if (!_startConfirmed) {
						_startAborted = true;
					}
					return _startConfirmed;
				}
			}
			finally {
				_saveGate.Release();
			}
		}

		private string NotStartedMessage => $"Dnevnik operacija nije dostupan; {Describe(Kind).ToLowerInvariant()} nije počela.";

		/// <summary>Početna komanda za vrstu sesije: ime zapisa sesije u dnevniku.</summary>
		public static string StartCommandOf(string kind) => kind switch {
			RemoteServiceKinds.CourierAssist => AgentCommands.BeginCourierAssist,
			// Sesiju pokreće ishod Ok; zapis nosi kiosk-ov sessionId, ne RequestId te komande.
			RemoteServiceKinds.LocalService => AgentCommands.ServiceUnlockResult,
			_ => AgentCommands.BeginRemoteService,
		};

		/// <summary>Vrsta sesije po početnoj komandi (zapisi pre polja <see cref="RemoteServiceResult.Kind"/>).</summary>
		public static string KindOf(string startCommand) => startCommand switch {
			AgentCommands.BeginCourierAssist => RemoteServiceKinds.CourierAssist,
			AgentCommands.ServiceUnlockResult => RemoteServiceKinds.LocalService,
			_ => RemoteServiceKinds.RemoteService,
		};

		/// <summary>Početna komanda sesije (<see cref="AgentCommands.BeginRemoteService"/> ili <see cref="AgentCommands.BeginCourierAssist"/>).</summary>
		public static bool IsStartCommand(string command)
			=> command is AgentCommands.BeginRemoteService or AgentCommands.BeginCourierAssist or AgentCommands.ServiceUnlockResult;

		public IReadOnlyList<LayoutBox> Layout => _options.Layout;

		public int LockerBoxCount => _options.LockerBoxCount;

		/// <summary>Promena stanja sesije (faza, otvaranje, ishod, kraj); poziva se van lock-a, sa niti koja je promenu napravila.</summary>
		public event Action? Changed;

		public string Phase {
			get { lock (_lock) { return _phase; } }
		}

		/// <summary>Prijava kodom je uspela (ostaje true i posle kraja).</summary>
		public bool IsAuthenticated {
			get { lock (_lock) { return _authenticatedAt != null; } }
		}

		/// <summary>Kraj je zatražen ili završen: nova otvaranja se odbijaju.</summary>
		public bool IsEnding {
			get { lock (_lock) { return _ended != null; } }
		}

		public bool IsOpening {
			get { lock (_lock) { return _currentRun != null; } }
		}

		/// <summary>Vrata kojima je komanda upravo poslata (čeka se ishod), ili null.</summary>
		public int? DoorInProgress {
			get { lock (_lock) { return _doorInProgress; } }
		}

		public int RemainingAuthAttempts {
			get { lock (_lock) { return RemoteServiceLimits.MaxAuthAttempts - _failedAuthAttempts; } }
		}

		/// <summary>Rok prijave kodom; teče od prihvatanja sesije u workflow-u (do tada od početka).</summary>
		public DateTimeOffset AuthDeadline {
			get { lock (_lock) { return (_acceptedAt ?? _startedAt).AddSeconds(RemoteServiceLimits.AuthTimeoutSeconds); } }
		}

		public DateTimeOffset IdleDeadline {
			get { lock (_lock) { return _idleDeadline; } }
		}

		/// <summary>Moduli koji tokom sesije nisu odgovorili, uz one nedostupne pri početku.</summary>
		public IReadOnlyList<int> FailedModules {
			get {
				lock (_lock) {
					return _failedModules.Union(_options.UnavailableModulesAtStart).Order().ToList();
				}
			}
		}

		/// <summary>Poslednje otvaranje sa ishodom u ovoj sesiji (kopija), ili null.</summary>
		public DoorOpening? LastOpening {
			get { lock (_lock) { return _lastOpening == null ? null : Copy(_lastOpening); } }
		}

		/// <summary>Poslednji ishod otvaranja po vratima u ovoj sesiji.</summary>
		public IReadOnlyDictionary<int, string> LastOutcomeByDoor {
			get { lock (_lock) { return new Dictionary<int, string>(_lastOutcomeByDoor); } }
		}

		/// <summary>
		/// Poslednje poznato stanje vrata koja sesija prati (<see cref="DoorStateValues"/>): stanje iz odgovora na otvaranje, pa
		/// očitavanje praćenja vrata.
		/// </summary>
		public IReadOnlyDictionary<int, string> DoorStateByDoor {
			get { lock (_lock) { return new Dictionary<int, string>(_doorState); } }
		}

		/// <summary>
		/// Vrata koja su po poslednjem poznatom stanju možda otvorena (<see cref="DoorOpenOutcomes.OpenConfirmed"/> ili
		/// <see cref="DoorOpenOutcomes.OutcomeUnknown"/>); prvi dodir na „Zatvorio sam sva vrata" ih pokazuje.
		/// </summary>
		public IReadOnlyList<int> DoorsPossiblyOpen() => DoorsPossiblyOpen(out _);

		/// <inheritdoc cref="DoorsPossiblyOpen()"/>
		/// <param name="openingVersion">Za <see cref="EndFromScreenAsync"/>: kraj se potvrđuje samo ako posle ovog spiska nije
		/// počelo novo otvaranje.</param>
		public IReadOnlyList<int> DoorsPossiblyOpen(out int openingVersion)
		{
			lock (_lock) {
				openingVersion = _openingVersion;
				return _possiblyOpen.Order().ToList();
			}
		}

		/// <summary>
		/// Ishod <see cref="EndFromScreenAsync"/> (samo za ekran, ne ide Agentu): posle prikazanog spiska počelo je novo
		/// otvaranje, pa serviser treba da vidi novi spisak.
		/// </summary>
		public const string EndPromptOutdated = "EndPromptOutdated";

		// Pod _lock-om: rok neaktivnosti je prošao (ne teče dok otvaranje traje). Tajmer to vidi tek na otkucaju, pa ga
		// proveravaju i dodir i otvaranje.
		private bool IsIdleExpired()
			=> _phase == RemoteServicePhases.Active && _currentRun == null && _timeProvider.GetUtcNow() >= _idleDeadline;

		/// <summary>
		/// Početak sesije: status dobija operaciju, a dnevnik zapis sesije. Vraća da li je zapis upisan na disk; bez upisa
		/// handler ne pokreće sesiju.
		/// </summary>
		public async Task<bool> StartAsync()
		{
			bool saved = await SaveSessionAsync().ConfigureAwait(false);
			// Operacija se objavljuje tek kad zapis postoji: Agent koji odmah pita GetCommandResult ne sme dobiti ResultNotFound,
			// a redni broj početnog stanja se ne objavljuje ponovo.
			if (saved) {
				int initialSequence;
				lock (_lock) {
					initialSequence = _lastVisibleSequence;    // upisi početnog stanja vrata
				}
				_status?.SetOperation(SessionId, Kind);
				_status?.SetOperationSequence(SessionId, initialSequence);
			}
			string baseline;
			lock (_lock) {
				baseline = _doorStatesBaselineAt is { } at
					? $"početno stanje vrata od {at:HH:mm:ss}, nisu zatvorena [{string.Join(", ", _doorStates.Select(d => $"{d.DoorNumber} {d.State}"))}]"
					: "početno stanje vrata nepoznato";
			}
			var login = IsLocalService
				? $"otključana servisnim ključem (pokušaj {_options.UnlockAttemptId}, raspored {(_options.Layout.Count > 0 ? $"{_options.Layout.Count} poz." : "nema — unos broja vrata")})"
				: $"čeka se prijava (kod {_options.PresenceCode}, rok {RemoteServiceLimits.AuthTimeoutSeconds} s)";
			_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: početak ({Kind}), {login}; " +
									$"rok neaktivnosti {_options.IdleTimeout.TotalSeconds:0} s, vrata {LockerBoxCount}, " +
									$"izbačena iz rasporeda [{string.Join(", ", _options.IgnoredDoors)}], " +
									$"nedostupni moduli [{string.Join(", ", _options.UnavailableModulesAtStart)}], {baseline}" +
									(saved ? "." : "; zapis sesije NIJE upisan u dnevnik."));
			// Tajmer rokova kreće tek kad workflow prihvati sesiju (MarkWorkflowEnteredAsync): istek ne sme da završi sesiju dok
			// početak još može biti odbijen.
			return saved;
		}

		/// <summary>
		/// Praćenje vrata (<see cref="RemoteServiceSessionOptions.DoorScanInterval"/>), posle ulaska sesije u workflow: vrata
		/// koja sesija prati, a nisu zatvorena, čitaju se modul po modul dok čitanje ne pokaže zatvoreno. Bez podešenog razmaka
		/// ne radi ništa; ponovljen poziv ne smeta.
		/// </summary>
		public void StartDoorScan()
		{
			if (_options.DoorScanInterval is not { } interval) {
				return;
			}
			lock (_lock) {
				if (_scanStarted || _ended != null || _disposed) {
					return;
				}
				_scanStarted = true;
			}
			_ = Task.Run(() => ScanDoorsAsync(interval));
		}

		/// <summary>Kod sa numeričke tastature ili skenera (QR nosi isti broj). Unos se loguje u celini.</summary>
		public async Task<PresenceCodeResult> SubmitPresenceCodeAsync(string code)
		{
			await CheckDeadlinesAsync().ConfigureAwait(false);
			var entered = code.Trim();
			PresenceCodeResult result;
			int attempts;
			lock (_lock) {
				// Iscrpljeni pokušaji zatvaraju prijavu odmah, ne tek kad kraj (AuthFailed) počne posle upisa u dnevnik.
				if (_phase != RemoteServicePhases.AwaitingTechnician || _ended != null || _failedAuthAttempts >= RemoteServiceLimits.MaxAuthAttempts) {
					result = PresenceCodeResult.NotAwaiting;
					attempts = _failedAuthAttempts;
				}
				else {
					_sequence++;
					_lastVisibleSequence = _sequence;
					if (string.Equals(entered, _options.PresenceCode, StringComparison.Ordinal)) {
						_phase = RemoteServicePhases.Active;
						_authenticatedAt = _timeProvider.GetUtcNow();
						_idleDeadline = _authenticatedAt.Value + _options.IdleTimeout;
						result = PresenceCodeResult.Accepted;
					}
					else {
						_failedAuthAttempts++;
						result = _failedAuthAttempts >= RemoteServiceLimits.MaxAuthAttempts ? PresenceCodeResult.Failed : PresenceCodeResult.Rejected;
					}
					attempts = _failedAuthAttempts;
				}
			}
			switch (result) {
				case PresenceCodeResult.NotAwaiting:
					_logger?.LogWarning($"{nameof(RemoteServiceSession)} {SessionId}: kod {entered} unet kad sesija ne čeka prijavu; zanemaren.");
					return result;
				case PresenceCodeResult.Accepted:
					_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: {(IsCourierAssist ? "kurir" : "serviser")} prijavljen kodom {entered}.");
					break;
				default:
					_logger?.LogWarning($"{nameof(RemoteServiceSession)} {SessionId}: pogrešan kod {entered}, pokušaj {attempts} od {RemoteServiceLimits.MaxAuthAttempts}.");
					break;
			}
			await SaveAndPublishAsync().ConfigureAwait(false);
			if (result == PresenceCodeResult.Failed) {
				await EndAsync(RemoteServiceEndModes.AuthFailed).ConfigureAwait(false);
			}
			return result;
		}

		/// <summary>Dodir na ekranu u fazi <see cref="RemoteServicePhases.Active"/> produžava rok neaktivnosti.</summary>
		public void Touch()
		{
			lock (_lock) {
				// Istekla sesija se ne produžava: kraj je na sledećem otkucaju tajmera.
				if (_phase == RemoteServicePhases.Active && _ended == null && !IsIdleExpired()) {
					var deadline = _timeProvider.GetUtcNow() + _options.IdleTimeout;
					if (deadline > _idleDeadline) {
						_idleDeadline = deadline;
					}
				}
			}
		}

		/// <summary>
		/// Pokreće otvaranje: zadata vrata redom, ili sva (1..<see cref="LockerBoxCount"/>, uključujući servisna). Ponovljena
		/// vrata u spisku se otvaraju jednom. Za otvaranje iz portala <paramref name="requestId"/> je ID komande
		/// <see cref="AgentCommands.OpenDoors"/>, koja dobija svoj zapis u dnevniku.
		///
		/// Pomoć kuriru prima samo <see cref="DoorOpenSources.Portal"/> i tačno jedna vrata, bez <paramref name="all"/> i bez
		/// ponavljanja (inače <see cref="AgentResultCodes.InvalidRequest"/>, pre provere stanja sesije); zauzeta vrata se ne
		/// odbijaju.
		/// </summary>
		public async Task<OpenDoorsStart> StartOpenDoorsAsync(IReadOnlyList<int>? doorNumbers, bool all, string source,
															   string? requestId = null, string fingerprint = "")
		{
			// Pravila pomoći kuriru zavise samo od zahteva, pa važe pre stanja sesije (i pre prijave): prvo oblik (InvalidRequest),
			// pa servisna vrata.
			if (IsCourierAssist && CourierAssistRejection(doorNumbers, all, source, _options.ServiceDoorNumber) is { } rejection) {
				_logger?.LogWarning($"{nameof(RemoteServiceSession)} {SessionId}: otvaranje ({source}{(requestId != null ? $", {requestId}" : "")}) " +
									$"odbijeno: {rejection.Message}");
				return new(rejection.ResultCode, rejection.Message);
			}
			IReadOnlyList<int> doors = all
				? Enumerable.Range(1, LockerBoxCount).ToList()
				: (doorNumbers ?? []).Distinct().ToList();
			OpenDoorsRun? run = null;
			lock (_lock) {
				if (_phase == RemoteServicePhases.Ended || _ended != null) {
					return new(AgentResultCodes.NoServiceSession, "Servisna sesija je završena.");
				}
				if (!_startConfirmed) {
					// Dok prihvatanje nije na disku, početak još može da ne uspe (FailStartAsync), a tada nijedno otvaranje ne sme da teče.
					return new(AgentResultCodes.NotReady, "Servisna sesija još počinje.");
				}
				if (_phase == RemoteServicePhases.AwaitingTechnician) {
					return new(AgentResultCodes.TechnicianNotPresent, "Serviser se još nije prijavio na ekranu kioska.");
				}
				if (_currentRun != null) {
					return new(AgentResultCodes.Busy, "Otvaranje je u toku.");
				}
				if (!IsIdleExpired()) {
					if (doors.Count == 0) {
						return new(AgentResultCodes.InvalidDoor, "Nije zadato nijedno vrata.");
					}
					var invalid = doors.Where(d => d < 1 || d > LockerBoxCount).ToList();
					if (invalid.Count > 0) {
						return new(AgentResultCodes.InvalidDoor, $"Vrata van 1..{LockerBoxCount}: {string.Join(", ", invalid)}.");
					}
					run = new OpenDoorsRun(requestId, source, doors) { CreatedUtc = _timeProvider.GetUtcNow(), Fingerprint = fingerprint };
					_currentRun = run;
					_openingVersion++;
					if (requestId != null) {
						_runs[requestId] = run;
					}
				}
			}
			if (run == null) {
				// Rok neaktivnosti je prošao pre otkucaja tajmera: vrata se ne otvaraju, a sesija se završava odmah (IdleTimeout).
				// Kraj van lock-a: EndAsync javlja promenu i čita vrata.
				_ = CheckDeadlinesSafeAsync();
				return new(AgentResultCodes.NoServiceSession, "Servisna sesija je istekla (rok neaktivnosti).");
			}
			_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: otvaranje ({source}{(requestId != null ? $", {requestId}" : "")}) " +
									$"vrata [{string.Join(", ", doors)}].");
			Changed?.Invoke();
			if (requestId != null && !await SaveRunAsync(run).ConfigureAwait(false)) {
				_logger?.LogError($"{nameof(RemoteServiceSession)} {SessionId}: zapis otvaranja {requestId} nije upisan u dnevnik; " +
								  "namera za svaka vrata se i dalje upisuje pre slanja.");
			}
			var completion = Task.Run(() => RunOpenDoorsAsync(run));
			return new(AgentResultCodes.InProgress, null, completion);
		}

		// Pomoć kuriru: operater iz portala otvara jedna po jedna vrata; ekran nema dugmad za otvaranje.
		/// <summary>
		/// Otvaranje koje pomoć kuriru ne dozvoljava: oblik zahteva (<see cref="AgentResultCodes.InvalidRequest"/>), pa servisna
		/// vrata (<see cref="AgentResultCodes.ServiceDoorNotAllowed"/>); <c>null</c> = dozvoljeno.
		/// </summary>
		internal static (string ResultCode, string Message)? CourierAssistRejection(IReadOnlyList<int>? doorNumbers, bool all, string source,
																					 int serviceDoorNumber = 0)
		{
			if (source != DoorOpenSources.Portal) {
				return (AgentResultCodes.InvalidRequest, $"U pomoći kuriru vrata se otvaraju samo iz portala (izvor {source}).");
			}
			if (all) {
				return (AgentResultCodes.InvalidRequest, "U pomoći kuriru nije dozvoljeno otvaranje svih vrata.");
			}
			if (doorNumbers is not { Count: 1 }) {
				return (AgentResultCodes.InvalidRequest, $"U pomoći kuriru zadaju se tačno jedna vrata (zadato {doorNumbers?.Count ?? 0}).");
			}
			if (serviceDoorNumber > 0 && doorNumbers.Contains(serviceDoorNumber)) {
				return (AgentResultCodes.ServiceDoorNotAllowed, $"U pomoći kuriru se ne otvaraju servisna vrata ({serviceDoorNumber}).");
			}
			return null;
		}

		/// <summary>Rezultat otvaranja iz portala dok sesija postoji u memoriji; <c>null</c> za nepoznat ID.</summary>
		public OpenDoorsResult? GetOpenDoorsResult(string requestId)
		{
			lock (_lock) {
				return _runs.TryGetValue(requestId, out var run) ? BuildRunResult(run, agentView: true) : null;
			}
		}

		/// <summary>
		/// Rezultat sesije za Agenta: upisi posle <paramref name="afterSequence"/>, najviše <see cref="RemoteServiceLimits.MaxEntriesPerResult"/>;
		/// stanje vrata samo uz <paramref name="includeDoorStates"/>.
		/// </summary>
		public RemoteServiceResult GetResult(int? afterSequence = null, bool includeDoorStates = false)
		{
			lock (_lock) {
				// Dok sesija traje Agent vidi poslednje stanje upisano na disk; kraj vidi iz memorije, kao i dnevnik.
				var result = !_endSettled && _persisted != null ? _persisted : BuildFullResult();
				return Page(result, afterSequence, includeDoorStates);
			}
		}

		/// <summary>
		/// Serviser je na ekranu potvrdio da je zatvorio sva vrata. Sa <paramref name="openingVersion"/> iz
		/// <see cref="DoorsPossiblyOpen(out int)"/> kraj počinje samo ako od prikazanog spiska nije počelo novo otvaranje (npr.
		/// iz portala); inače <see cref="EndPromptOutdated"/>. Pomoć kuriru nema kraj sa ekrana (izmena zahteva 22.12.2026: samo
		/// portal ili istek roka) → <see cref="AgentResultCodes.InvalidRequest"/>, sesija se ne menja.
		/// </summary>
		public Task<(string ResultCode, RemoteServiceResult? Result)> EndFromScreenAsync(int? openingVersion = null)
			=> IsCourierAssist
				? Task.FromResult<(string, RemoteServiceResult?)>((AgentResultCodes.InvalidRequest, null))
				: EndAsync(RemoteServiceEndModes.ScreenConfirmed, openingVersion);

		/// <summary><see cref="AgentCommands.EndRemoteService"/>: pre prijave servisera sesija se završava kao <see cref="RemoteServiceEndModes.PortalCancelled"/>.</summary>
		public Task<(string ResultCode, RemoteServiceResult? Result)> EndFromPortalAsync() => EndAsync(RemoteServiceEndModes.PortalConfirmed);

		/// <summary>
		/// Početak koji workflow nije prihvatio: sesija se završava kao <see cref="RemoteServiceEndModes.PortalCancelled"/>, a
		/// jedini završni zapis nosi <paramref name="outcome"/> (ponovljen početak i GetCommandResult dobijaju isto odbijanje,
		/// nikad prolazno Completed). Ako zapis nije upisan na disk, memorija dnevnika dobija <paramref name="ifNotSaved"/>, i to
		/// pre objave kraja (status ne objavi kraj dok je u dnevniku ishod koji će se još menjati). Vraća da li je zapis upisan.
		/// </summary>
		public async Task<bool> AbortStartAsync((string ResultCode, string Message) outcome, (string ResultCode, string Message) ifNotSaved)
		{
			// Rezervacija je već oslobođena: čitanje vrata bi ponovo zaustavilo DoorWatcher, a ništa ga posle ne bi pokrenulo.
			await EndAsync(RemoteServiceEndModes.PortalCancelled, outcome: outcome, outcomeIfNotSaved: ifNotSaved, abortStart: true, readDoorsAllowed: false)
				.ConfigureAwait(false);
			lock (_lock) {
				return _endSaved;
			}
		}

		/// <summary>
		/// Workflow je prihvatio sesiju, ali prihvatanje nije upisano na disk: sesija se završava (rezervacija se oslobađa krajem),
		/// a zapis i odgovor nose <paramref name="outcome"/>, kao početak koji nije uspeo. Vrata se ne čitaju: pre potvrde se ne
		/// otvaraju (<see cref="StartOpenDoorsAsync"/>).
		/// </summary>
		public Task FailStartAsync((string ResultCode, string Message) outcome)
			=> EndAsync(RemoteServiceEndModes.PortalCancelled, outcome: outcome, outcomeIfNotSaved: outcome, abortStart: true, readDoorsAllowed: false);

		/// <summary>Proverava rok prijave i rok neaktivnosti (ne teče dok otvaranje traje); po isteku završava sesiju.</summary>
		public async Task CheckDeadlinesAsync()
		{
			string? mode = null;
			lock (_lock) {
				// Pre prihvatanja u workflow-u rokovi ne teku: početak još može biti odbijen, a ishod daje samo to odbijanje.
				if (_ended != null || _acceptedAt == null) {
					return;
				}
				var now = _timeProvider.GetUtcNow();
				if (_phase == RemoteServicePhases.AwaitingTechnician && now >= (_acceptedAt ?? _startedAt).AddSeconds(RemoteServiceLimits.AuthTimeoutSeconds)) {
					mode = RemoteServiceEndModes.AuthTimeout;
				}
				else if (_phase == RemoteServicePhases.Active && _currentRun == null && now >= _idleDeadline) {
					mode = RemoteServiceEndModes.IdleTimeout;
				}
			}
			if (mode != null) {
				await EndAsync(mode).ConfigureAwait(false);
			}
		}

		public void Dispose()
		{
			lock (_lock) {
				_deadlineTimer?.Dispose();
				_deadlineTimer = null;
				_disposed = true;
				WakeScanner();
			}
		}

		// Pod _lock-om: praćenje vrata ponovo računa šta čita (kraj otvaranja, kraj sesije).
		private void WakeScanner()
		{
			var wake = _scanWake;
			_scanWake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			wake.TrySetResult();
		}

		private async Task ScanDoorsAsync(TimeSpan interval)
		{
			_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: praćenje vrata (razmak čitanja modula {interval.TotalSeconds:0.#} s).");
			try {
				while (true) {
					Task wake;
					int? module;
					TimeSpan wait;
					lock (_lock) {
						if (_ended != null || _disposed) {
							return;
						}
						wake = _scanWake.Task;
						// Otvaranje ima prednost: između njegovih vrata se ne čita.
						(module, wait) = _currentRun != null ? ((int?)null, TimeSpan.Zero) : NextScanModule(interval);
					}
					if (module == null) {
						await wake.ConfigureAwait(false);
						continue;
					}
					if (wait > TimeSpan.Zero) {
						await Task.WhenAny(wake, Task.Delay(wait, _timeProvider)).ConfigureAwait(false);
						continue;
					}
					await ScanModuleAsync(module.Value).ConfigureAwait(false);
				}
			}
			catch (Exception ex) {
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: praćenje vrata je prekinuto greškom");
			}
		}

		// Pod _lock-om: modul sa vratima koja nisu zatvorena, koji je najduže čekao; Wait > 0 = ni jedan još nije na redu.
		private (int? Module, TimeSpan Wait) NextScanModule(TimeSpan interval)
		{
			int? best = null;
			var bestWait = TimeSpan.MaxValue;
			long bestScannedAt = long.MaxValue;
			foreach (var module in _scanDoors.Select(ModuleOf).Distinct()) {
				long scannedAt = _moduleScannedAt.GetValueOrDefault(module);
				var wait = TimeSpan.Zero;
				if (scannedAt != 0) {
					wait = (_modulesDown.Contains(module) ? __failedModuleScanInterval : interval) - _timeProvider.GetElapsedTime(scannedAt);
					if (wait < TimeSpan.Zero) {
						wait = TimeSpan.Zero;
					}
				}
				if (wait < bestWait || (wait == bestWait && scannedAt < bestScannedAt)) {
					(best, bestWait, bestScannedAt) = (module, wait, scannedAt);
				}
			}
			return best == null ? (null, TimeSpan.Zero) : (best, bestWait);
		}

		// Jedno čitanje modula u praćenju; upis (ako ga ima) ide u dnevnik pod gate-om, pa kraj sesije čeka i njega.
		private async Task ScanModuleAsync(int module)
		{
			await _controllerGate.WaitAsync().ConfigureAwait(false);
			try {
				lock (_lock) {
					if (_ended != null || _disposed || _currentRun != null) {
						return;
					}
				}
				await WaitForControllerAsync().ConfigureAwait(false);
				lock (_lock) {
					// Otvaranje ili kraj su mogli stići tokom razmaka magistrale: tada se ne čita.
					if (_ended != null || _disposed || _currentRun != null) {
						return;
					}
				}
				DoorStatusCode[]? statuses;
				try {
					statuses = await _controller.CheckDoorMultiple(module, _options.ReceiveTimeout, CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception ex) {
					_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: čitanje modula {module} u praćenju vrata nije uspelo");
					statuses = null;
				}
				finally {
					MarkCommandFinished();
				}
				bool changed;
				lock (_lock) {
					_moduleScannedAt[module] = Math.Max(1, _timeProvider.GetTimestamp());
					changed = RecordModuleReading(module, statuses, _timeProvider.GetUtcNow());
					if (statuses != null) {
						_modulesDown.Remove(module);
					}
					else if (_modulesDown.Add(module)) {
						_logger?.LogWarning($"{nameof(RemoteServiceSession)} {SessionId}: modul {module} ne odgovara u praćenju vrata.");
						AddModuleError(module);
						changed = true;
					}
				}
				if (changed) {
					await SaveAndPublishAsync().ConfigureAwait(false);
				}
			}
			finally {
				_controllerGate.Release();
			}
		}

		// Pod _lock-om: čitanje modula (statuses null = modul nije odgovorio → nepoznato). Upis samo za vrata koja sesija prati.
		private bool RecordModuleReading(int module, DoorStatusCode[]? statuses, DateTimeOffset readAt)
		{
			var (first, last) = DoorWatcher.GetModuleDoorRange(module, LockerBoxCount, _controller.NumberOfDoorsPerController);
			bool changed = false;
			for (int door = first; door <= last; door++) {
				bool? isOpen = statuses != null && door - first < statuses.Length ? statuses[door - first].IsOpen : null;
				changed |= RecordDoorState(door, StateOf(isOpen), readAt, track: false);
			}
			return changed;
		}

		/// <summary>
		/// Pod _lock-om: upis stanja vrata ako se razlikuje od poslednjeg poznatog. Vrata bez poznatog stanja dobijaju upis samo
		/// sa <paramref name="track"/> (otvaranje u sesiji, početno stanje); <paramref name="initial"/>: zatvorena se samo pamte.
		/// Praćenje: <paramref name="track"/> vrata koja nisu zatvorena ulaze u čitanje, a zatvorena izlaze iz njega.
		/// </summary>
		private bool RecordDoorState(int door, string state, DateTimeOffset readAt, bool track, bool initial = false)
		{
			if (state == DoorStateValues.Closed) {
				_scanDoors.Remove(door);
			}
			else if (track) {
				_scanDoors.Add(door);
			}
			// Spisak za potvrdu kraja na ekranu (DoorsPossiblyOpen) prati i očitano stanje: zatvorena vrata izlaze, a otvorena
			// ulaze (nova vrata na spisku menjaju verziju, pa ranije prikazan spisak više ne potvrđuje kraj).
			if (state == DoorStateValues.Closed) {
				_possiblyOpen.Remove(door);
			}
			else if (state == DoorStateValues.Open && _possiblyOpen.Add(door) && !initial) {
				_openingVersion++;
			}
			bool known = _doorState.TryGetValue(door, out var previous);
			if ((known && previous == state) || (!known && !track)) {
				return false;
			}
			_doorState[door] = state;
			if (initial && state == DoorStateValues.Closed) {
				return false;
			}
			_sequence++;
			_lastVisibleSequence = _sequence;
			_doorStates.Add(new DoorStateChange { Sequence = _sequence, DoorNumber = door, State = state, ReadAtUtc = readAt });
			if (!initial) {
				_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: vrata {door}: {(known ? previous : "?")} → {state}.");
			}
			return true;
		}

		private static string StateOf(bool? isOpen)
			=> isOpen switch { true => DoorStateValues.Open, false => DoorStateValues.Closed, null => DoorStateValues.Unknown };

		private async Task CheckDeadlinesSafeAsync()
		{
			try {
				await CheckDeadlinesAsync().ConfigureAwait(false);
			}
			catch (Exception ex) {
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: provera rokova nije uspela");
			}
		}

		/// <summary>
		/// Kraj sesije. Dok otvaranje traje → <see cref="AgentResultCodes.Busy"/>. Prvi zahtev određuje način kraja; svi zahtevi
		/// dobijaju isti rezultat, posle upisa kraja.
		/// </summary>
		private async Task<(string ResultCode, RemoteServiceResult? Result)> EndAsync(string requestedMode, int? expectedOpeningVersion = null,
																						(string ResultCode, string Message)? outcome = null,
																						(string ResultCode, string Message)? outcomeIfNotSaved = null,
																						bool abortStart = false, bool readDoorsAllowed = true)
		{
			TaskCompletionSource<RemoteServiceResult> ended;
			string mode = requestedMode;
			bool runEnd = false;
			bool readDoors = false;
			lock (_lock) {
				if (_ended != null) {
					ended = _ended;
				}
				else {
					if (_currentRun != null) {
						return (AgentResultCodes.Busy, null);
					}
					if (expectedOpeningVersion is { } version && version != _openingVersion) {
						return (EndPromptOutdated, null);
					}
					runEnd = true;
					mode = requestedMode == RemoteServiceEndModes.PortalConfirmed && _phase == RemoteServicePhases.AwaitingTechnician
						? RemoteServiceEndModes.PortalCancelled
						: requestedMode;
					// Pre prijave ništa nije otvarano, pa se stanje vrata ne čita; ni kad workflow nije prihvatio sesiju (odbijen
					// početak): čitanje bi ponovo zaustavilo DoorWatcher posle oslobađanja rezervacije.
					// Pre potvrde početka vrata se ne otvaraju (StartOpenDoorsAsync), pa nema šta da se čita.
					readDoors = _phase == RemoteServicePhases.Active && _startConfirmed && readDoorsAllowed;
					_startAborted |= abortStart;
					_endMode = mode;
					_endOutcome = outcome;
					_endOutcomeIfNotSaved = outcomeIfNotSaved;
					_ended = new TaskCompletionSource<RemoteServiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
					ended = _ended;
					_deadlineTimer?.Dispose();
					_deadlineTimer = null;
					WakeScanner();
				}
			}
			if (runEnd) {
				Changed?.Invoke();
				// Čitanje vrata i upis kraja nikad na niti pozivaoca (UI, lock dispatcher-a): NCU nema razmak, pa bi prvo
				// čitanje modula počelo sinhrono.
				await Task.Run(() => RunEndAsync(mode, readDoors, ended)).ConfigureAwait(false);
			}
			return (AgentResultCodes.Completed, await ended.Task.ConfigureAwait(false));
		}

		private async Task RunEndAsync(string mode, bool readDoors, TaskCompletionSource<RemoteServiceResult> ended)
		{
			_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: kraj ({mode})" + (readDoors ? ", čitanje stanja vrata." : "."));
			List<int> doorsNotClosed = [];
			var endReadings = new List<(int Module, DoorStatusCode[]? Statuses, DateTimeOffset ReadAt)>();
			// Čeka čitanje iz praćenja vrata koje je bilo u toku (njegov upis ide pre kraja); posle toga praćenje ne čita.
			await _controllerGate.WaitAsync().ConfigureAwait(false);
			try {
				if (readDoors) {
					doorsNotClosed = await ReadDoorsNotClosedAsync(endReadings).ConfigureAwait(false);
				}
				else {
					// Pre prijave ništa nije otvarano, pa se ne čita; vrata za koja je poznato da nisu zatvorena (početno stanje,
					// praćenje) ipak ulaze u spisak.
					lock (_lock) {
						doorsNotClosed = _doorState.Where(d => d.Value != DoorStateValues.Closed).Select(d => d.Key).Order().ToList();
					}
				}
			}
			catch (Exception ex) {
				// ReadDoorsNotClosedAsync hvata greške po modulu; ovo je samo zaštita da sesija ipak završi.
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: čitanje stanja vrata na kraju nije uspelo");
			}
			finally {
				_controllerGate.Release();
			}
			RemoteServiceResult result;
			lock (_lock) {
				_phase = RemoteServicePhases.Ended;
				_endedAt = _timeProvider.GetUtcNow();
				_doorsNotClosed = doorsNotClosed;
				// Greške modula i stanje iz završnog čitanja postaju vidljivi tek sa krajem (isti upis u dnevnik), ne modul po modul.
				foreach (var (module, statuses, readAt) in endReadings) {
					if (statuses == null) {
						AddModuleError(module, readAt);
					}
					RecordModuleReading(module, statuses, readAt);
				}
				_sequence++;
				_lastVisibleSequence = _sequence;
				result = Page(BuildFullResult(), afterSequence: null);
			}
			bool saved = await SaveSessionAsync().ConfigureAwait(false);
			foreach (var delay in _options.EndSaveRetryDelays) {
				if (saved) {
					break;
				}
				await Task.Delay(delay, _timeProvider).ConfigureAwait(false);
				saved = await SaveSessionAsync().ConfigureAwait(false);
			}
			// Odluka pod istim gate-om kao DecideStartAsync, posle svih započetih upisa: potvrda početka je možda upravo stigla.
			await _saveGate.WaitAsync().ConfigureAwait(false);
			try {
				lock (_lock) {
					_endSaved = saved;
					// Kraj koji nije na disku, a početak nije potvrđen (kraj sa ekrana pre potvrde): na disku je samo nepotvrđen
					// početak (posle pada OutcomeUnknown), pa je ishod „nije počela“, kao kad potvrda nije upisana.
					if (!saved && (_endOutcomeIfNotSaved != null || !_startConfirmed)) {
						_endOutcome = _endOutcomeIfNotSaved ?? (AgentResultCodes.InternalError, NotStartedMessage);
						_startAborted |= !_startConfirmed;
					}
				}
			}
			finally {
				_saveGate.Release();
			}
			if (!saved) {
				// Memorija dnevnika dobija konačan ishod pre objave kraja (SaveAsync menja memoriju i kad upis na disk ne uspe).
				await SaveSessionAsync().ConfigureAwait(false);
			}
			if (!saved) {
				_logger?.LogError($"{nameof(RemoteServiceSession)} {SessionId}: kraj sesije nije upisan u dnevnik; posle restarta bi bio zaključen kao {RemoteServiceEndModes.ProcessRestart}.");
			}
			await SaveUnsavedRunsAsync(final: true).ConfigureAwait(false);
			lock (_lock) {
				_endSettled = true;
			}
			_status?.SetOperationSequence(SessionId, result.LastSequence);
			_status?.ClearOperation(SessionId);
			_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: završena ({mode}); otvaranja {CountOpenings()}, " +
									$"vrata bez „zatvoreno\" [{string.Join(", ", doorsNotClosed)}].");
			ended.TrySetResult(result);
			Changed?.Invoke();
			try {
				_onEnded?.Invoke(this);
			}
			catch (Exception ex) {
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: obrada kraja sesije nije uspela");
			}
		}

		private int CountOpenings()
		{
			lock (_lock) {
				return _openings.Count;
			}
		}

		// Jedno čitanje po modulu, bez ponavljanja; modul bez odgovora → sva njegova vrata ulaze u spisak i greška modula.
		// readings: odgovori po modulu (null = modul nije odgovorio), za stanje vrata u kraju sesije.
		private async Task<List<int>> ReadDoorsNotClosedAsync(List<(int Module, DoorStatusCode[]? Statuses, DateTimeOffset ReadAt)> readings)
		{
			var notClosed = new List<int>();
			int perModule = _controller.NumberOfDoorsPerController;
			int modules = DoorWatcher.GetModuleCount(LockerBoxCount, perModule);
			for (int module = 1; module <= modules; module++) {
				var (first, last) = DoorWatcher.GetModuleDoorRange(module, LockerBoxCount, perModule);
				await WaitForControllerAsync().ConfigureAwait(false);
				DoorStatusCode[]? statuses;
				try {
					statuses = await _controller.CheckDoorMultiple(module, _options.ReceiveTimeout, CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception ex) {
					_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: čitanje modula {module} na kraju nije uspelo");
					statuses = null;
				}
				finally {
					MarkCommandFinished();
				}
				readings.Add((module, statuses, _timeProvider.GetUtcNow()));
				if (statuses == null) {
					_logger?.LogWarning($"{nameof(RemoteServiceSession)} {SessionId}: modul {module} nije odgovorio na čitanje na kraju.");
					notClosed.AddRange(Enumerable.Range(first, last - first + 1));
					continue;
				}
				for (int door = first; door <= last && door - first < statuses.Length; door++) {
					if (statuses[door - first].IsOpen) {
						notClosed.Add(door);
					}
				}
			}
			return notClosed;
		}

		private async Task RunOpenDoorsAsync(OpenDoorsRun run)
		{
			var failedModules = new HashSet<int>();
			try {
				foreach (var door in run.Doors) {
					int module = ModuleOf(door);
					if (failedModules.Contains(module)) {
						// Modul nije odgovorio na prethodna vrata ovog otvaranja: komanda se ne šalje.
						lock (_lock) {
							CompleteOpening(run, NewOpening(run, door), DoorOpenOutcomes.ModuleUnavailable);
						}
						await SaveAndPublishAsync().ConfigureAwait(false);
						continue;
					}

					await _controllerGate.WaitAsync().ConfigureAwait(false);
					try {
						await OpenDoorAsync(run, door, module, failedModules).ConfigureAwait(false);
					}
					finally {
						_controllerGate.Release();
					}
					await SaveAndPublishAsync().ConfigureAwait(false);
				}
			}
			catch (Exception ex) {
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: otvaranje je prekinuto greškom");
			}
			finally {
				lock (_lock) {
					run.Finished = true;
					_doorInProgress = null;
					var deadline = _timeProvider.GetUtcNow() + _options.IdleTimeout;
					if (deadline > _idleDeadline) {
						_idleDeadline = deadline;
					}
				}
				// Završni zapis pre oslobađanja sesije (_currentRun): kraj sesije (Busy dotle) ga tako uvek vidi upisanog ili u
				// _unsavedRuns, nikad između.
				bool unsaved = false;
				if (run.RequestId != null) {
					await _runSaveGate.WaitAsync().ConfigureAwait(false);
					try {
						if (await SaveRunAsync(run).ConfigureAwait(false)) {
							lock (_lock) {
								run.FinalSaved = true;
							}
						}
						else {
							_logger?.LogError($"{nameof(RemoteServiceSession)} {SessionId}: kraj otvaranja {run.RequestId} nije upisan u dnevnik; upis se ponavlja.");
							lock (_lock) {
								_unsavedRuns.Add(run);
							}
							unsaved = true;
						}
					}
					finally {
						_runSaveGate.Release();
					}
				}
				lock (_lock) {
					_currentRun = null;
					WakeScanner();
				}
				if (unsaved) {
					StartSaveRetry();
				}
				Changed?.Invoke();
			}
		}

		// Jedna vrata otvaranja, pod gate-om kontrolera: namera u dnevnik, jedno slanje, ishod i stanje vrata iz odgovora.
		private async Task OpenDoorAsync(OpenDoorsRun run, int door, int module, HashSet<int> failedModules)
		{
			await WaitForControllerAsync().ConfigureAwait(false);
			DoorOpening opening;
			lock (_lock) {
				opening = NewOpening(run, door);
				opening.Outcome = DoorOpenOutcomes.OutcomeUnknown;
				_openings.Add(opening);    // namera: van LastSequence dok ishod ne stigne
				_doorInProgress = door;
			}
			Changed?.Invoke();
			if (!await SaveSessionAsync().ConfigureAwait(false)) {
				_logger?.LogError($"{nameof(RemoteServiceSession)} {SessionId}: namera za vrata {door} nije upisana u dnevnik; vrata se ne otvaraju.");
				lock (_lock) {
					_openings.Remove(opening);
					_doorInProgress = null;
					CompleteOpening(run, opening, DoorOpenOutcomes.NotStarted);
				}
				return;
			}

			DoorOpenAttempt attempt;
			try {
				attempt = await _controller.OpenDoorOnce(door, _options.ReceiveTimeout, CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception ex) {
				// Ne zna se da li je komanda otišla.
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: otvaranje vrata {door} nije uspelo");
				attempt = new DoorOpenAttempt(true, null);
			}
			finally {
				MarkCommandFinished();
			}
			if (attempt.Sent) {
				try {
					_invalidateDoorWatcher?.Invoke(door);
				}
				catch (Exception ex) {
					_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: poništavanje stanja vrata {door} u DoorWatcher-u nije uspelo");
				}
			}

			var outcome = !attempt.Sent ? DoorOpenOutcomes.ModuleUnavailable
						: attempt.Status is not { } status ? DoorOpenOutcomes.OutcomeUnknown
						: status.IsOpen ? DoorOpenOutcomes.OpenConfirmed
						: DoorOpenOutcomes.OpenNotConfirmed;
			bool moduleFailed = attempt.Status == null;
			lock (_lock) {
				_openings.Remove(opening);
				_doorInProgress = null;
				CompleteOpening(run, opening, outcome);
				if (moduleFailed) {
					failedModules.Add(module);
					AddModuleError(module);
					_modulesDown.Add(module);
				}
				else {
					_modulesDown.Remove(module);
				}
				// Stanje iz odgovora na otvaranje (bez dodatnog čitanja); vrata koja nisu zatvorena ulaze u praćenje. Komanda koja
				// nije poslata ne menja stanje.
				if (attempt.Sent) {
					RecordDoorState(door, StateOf(attempt.Status?.IsOpen), _timeProvider.GetUtcNow(), track: true);
				}
			}
			_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: vrata {door} ({run.Source}) → {outcome}" +
									(moduleFailed ? $"; modul {module} ne odgovara, ostala njegova vrata u ovom otvaranju se preskaču." : "."));
		}

		// Pod _lock-om. Redni broj se dodeljuje u trenutku slanja (namera), pa redosled upisa prati redosled komandi.
		private DoorOpening NewOpening(OpenDoorsRun run, int door)
		{
			_sequence++;
			return new DoorOpening {
				Sequence = _sequence,
				DoorNumber = door,
				Source = run.Source,
				RequestId = run.RequestId,
				AtUtc = _timeProvider.GetUtcNow(),
			};
		}

		// Pod _lock-om: ishod je konačan i vidljiv Agentu.
		private void CompleteOpening(OpenDoorsRun run, DoorOpening opening, string outcome)
		{
			opening.Outcome = outcome;
			_openings.Add(opening);
			run.Openings.Add(opening);
			_lastOutcomeByDoor[opening.DoorNumber] = outcome;
			_lastOpening = opening;
			TrackPossiblyOpen(_possiblyOpen, opening.DoorNumber, outcome);
			_lastVisibleSequence = Math.Max(_lastVisibleSequence, opening.Sequence);
			var deadline = _timeProvider.GetUtcNow() + _options.IdleTimeout;
			if (deadline > _idleDeadline) {
				_idleDeadline = deadline;
			}
		}

		// Pod _lock-om.
		private void AddModuleError(int module, DateTimeOffset? at = null)
		{
			_sequence++;
			_lastVisibleSequence = _sequence;
			_moduleErrors.Add(new ModuleError { Sequence = _sequence, ModuleNumber = module, AtUtc = at ?? _timeProvider.GetUtcNow() });
			_failedModules.Add(module);
		}

		private int ModuleOf(int door) => (door - 1) / _controller.NumberOfDoorsPerController + 1;

		/// <summary>
		/// Pre svake komande: DoorWatcher ne sme biti usred provere, a serijska magistrala traži razmak od kraja prethodne
		/// komande. Prva komanda sesije čeka ceo razmak, jer ne zna kad je DoorWatcher poslao svoju poslednju.
		/// </summary>
		private async Task WaitForControllerAsync()
		{
			if (_pauseDoorWatcher != null) {
				await _pauseDoorWatcher().ConfigureAwait(false);
			}
			if (_options.CommandGap <= TimeSpan.Zero) {
				return;
			}
			long last = Interlocked.Read(ref _lastCommandFinished);
			var remaining = last == 0 ? _options.CommandGap : _options.CommandGap - _timeProvider.GetElapsedTime(last);
			if (remaining > TimeSpan.Zero) {
				await _delay(remaining).ConfigureAwait(false);
			}
		}

		private void MarkCommandFinished() => Interlocked.Exchange(ref _lastCommandFinished, Math.Max(1, _timeProvider.GetTimestamp()));

		// Redni broj se objavljuje tek posle upisa na disk; neuspeo upis se ponavlja u pozadini. Ekran (Changed) vidi memoriju.
		private async Task<bool> SaveAndPublishAsync()
		{
			bool saved = await SaveSessionAsync().ConfigureAwait(false);
			if (saved) {
				PublishPersisted();
			}
			else {
				StartSaveRetry();
			}
			Changed?.Invoke();
			return saved;
		}

		private void PublishPersisted()
		{
			int sequence;
			lock (_lock) {
				if (_persisted == null || _ended != null) {
					return;    // kraj objavljuje svoj redni broj
				}
				sequence = _persisted.LastSequence;
			}
			_status?.SetOperationSequence(SessionId, sequence);
		}

		// Završni zapisi otvaranja iz portala koji nisu upisani: jedan pokušaj po zapisu. final (kraj sesije): zapis koji ni tada
		// nije upisan ostaje u memoriji dnevnika kao posle restarta (OutcomeUnknown, nije završeno), ne kao Completed koji disk nema.
		private async Task SaveUnsavedRunsAsync(bool final = false)
		{
			await _runSaveGate.WaitAsync().ConfigureAwait(false);
			try {
				List<OpenDoorsRun> runs;
				lock (_lock) {
					runs = _unsavedRuns.Where(r => !r.FinalSaved && !r.FinalUnknown).ToList();
				}
				foreach (var run in runs) {
					if (await SaveRunAsync(run).ConfigureAwait(false)) {
						lock (_lock) {
							run.FinalSaved = true;
							_unsavedRuns.Remove(run);
						}
					}
					else if (final) {
						_logger?.LogError($"{nameof(RemoteServiceSession)} {SessionId}: kraj otvaranja {run.RequestId} nije upisan ni na kraju sesije; ishod je nepoznat.");
						lock (_lock) {
							run.FinalUnknown = true;
							_unsavedRuns.Remove(run);
						}
						await SaveRunAsync(run, outcomeUnknown: true).ConfigureAwait(false);
					}
				}
			}
			finally {
				_runSaveGate.Release();
			}
		}

		private void StartSaveRetry()
		{
			lock (_lock) {
				if (_retryingSave || _ended != null || _disposed || _options.SaveRetryDelays.Count == 0) {
					return;
				}
				_retryingSave = true;
			}
			_ = Task.Run(RetrySaveAsync);
		}

		// Ponavlja upis dok ne uspe (ili dok se sesija ne završi: kraj ima svoja ponavljanja).
		private async Task RetrySaveAsync()
		{
			try {
				for (int attempt = 0; ; attempt++) {
					var delays = _options.SaveRetryDelays;
					await Task.Delay(delays[Math.Min(attempt, delays.Count - 1)], _timeProvider).ConfigureAwait(false);
					bool session;
					lock (_lock) {
						if ((!_saveFailed && _unsavedRuns.Count == 0) || _ended != null || _disposed) {
							_retryingSave = false;
							return;
						}
						session = _saveFailed;
					}
					if (session && await SaveSessionAsync().ConfigureAwait(false)) {
						_logger?.LogInformation($"{nameof(RemoteServiceSession)} {SessionId}: zapis sesije je upisan posle {attempt + 1}. ponavljanja.");
						PublishPersisted();
					}
					await SaveUnsavedRunsAsync().ConfigureAwait(false);
					Changed?.Invoke();
				}
			}
			catch (Exception ex) {
				lock (_lock) {
					_retryingSave = false;
				}
				_logger?.LogError(ex, $"{nameof(RemoteServiceSession)} {SessionId}: ponavljanje upisa sesije je prekinuto greškom");
			}
		}

		private async Task<bool> SaveSessionAsync()
		{
			await _saveGate.WaitAsync().ConfigureAwait(false);
			try {
				AgentOperationRecord record;
				RemoteServiceResult agentView;
				lock (_lock) {
					var ended = _phase == RemoteServicePhases.Ended;
					agentView = BuildFullResult();
					record = new AgentOperationRecord {
						RequestId = SessionId,
						Command = StartCommandOf(Kind),
						Fingerprint = _options.Fingerprint,
						// Početak koji nije potvrđen (DecideStartAsync) i kraj sa ekrana posle toga: „nije počela", ne Completed.
						ResultCode = !ended ? AgentResultCodes.InProgress
							: _endOutcome?.ResultCode ?? (_startAborted ? AgentResultCodes.InternalError : AgentResultCodes.Completed),
						Message = !ended ? null : _endOutcome?.Message ?? (_startAborted ? NotStartedMessage : $"{Describe(Kind)} je završena ({_endMode})."),
						Result = AgentJson.ToResult(BuildFullResult(includePending: true)),
						CreatedUtc = _startedAt,
						StartPending = !_workflowEntered || _startAborted,
					};
				}
				bool saved = await _journal.SaveAsync(record).ConfigureAwait(false);
				lock (_lock) {
					_saveFailed = !saved;
					if (saved) {
						_persisted = agentView;
						_startConfirmed |= !record.StartPending;
					}
				}
				return saved;
			}
			finally {
				_saveGate.Release();
			}
		}

		private async Task<bool> SaveRunAsync(OpenDoorsRun run, bool outcomeUnknown = false)
		{
			AgentOperationRecord record;
			lock (_lock) {
				var result = BuildRunResult(run);
				if (outcomeUnknown) {
					result.Finished = false;
				}
				record = new AgentOperationRecord {
					RequestId = run.RequestId!,
					Command = AgentCommands.OpenDoors,
					Fingerprint = run.Fingerprint,
					ResultCode = outcomeUnknown ? AgentResultCodes.OutcomeUnknown : run.Finished ? AgentResultCodes.Completed : AgentResultCodes.InProgress,
					Message = outcomeUnknown ? "Završni zapis otvaranja nije upisan na disk; ishod je nepoznat (kao posle restarta)." : null,
					Result = AgentJson.ToResult(result),
					CreatedUtc = run.CreatedUtc,
				};
			}
			return await _journal.SaveAsync(record).ConfigureAwait(false);
		}

		// Pod _lock-om. Kopije upisa: serijalizacija ide van lock-a. Namera (includePending) ide samo u dnevnik.
		private RemoteServiceResult BuildFullResult(bool includePending = false) => new() {
			SessionId = SessionId,
			Kind = Kind,
			Phase = _phase,
			EndMode = _phase == RemoteServicePhases.Ended ? _endMode : null,
			StartedAtUtc = _startedAt,
			AuthenticatedAtUtc = _authenticatedAt,
			EndedAtUtc = _endedAt,
			FailedAuthAttempts = _failedAuthAttempts,
			UnlockAttemptId = _options.UnlockAttemptId,
			IgnoredDoors = [.. _options.IgnoredDoors],
			UnavailableModulesAtStart = [.. _options.UnavailableModulesAtStart],
			DoorsNotClosed = _doorsNotClosed == null ? null : [.. _doorsNotClosed],
			Openings = _openings.Where(o => includePending || o.Sequence <= _lastVisibleSequence).OrderBy(o => o.Sequence).Select(Copy).ToList(),
			ModuleErrors = _moduleErrors.Select(e => new ModuleError { Sequence = e.Sequence, ModuleNumber = e.ModuleNumber, AtUtc = e.AtUtc }).ToList(),
			DoorStates = _doorStates.Select(d => new DoorStateChange { Sequence = d.Sequence, DoorNumber = d.DoorNumber, State = d.State, ReadAtUtc = d.ReadAtUtc }).ToList(),
			DoorStatesBaselineAtUtc = _doorStatesBaselineAt,
			LastSequence = _lastVisibleSequence,
		};

		// Pod _lock-om. agentView: dok sesija traje, samo ishodi koji su upisani na disk (završeno tek kad su svi upisani).
		private OpenDoorsResult BuildRunResult(OpenDoorsRun run, bool agentView = false)
		{
			var openings = run.Openings.OrderBy(o => o.Sequence).ToList();
			// Završeno je tek kad je završni zapis komande na disku (njega čita i GetCommandResult posle restarta); do tada ishodi
			// koliko ih je upisano u zapis sesije.
			if (agentView && !run.FinalSaved) {
				int persisted = _persisted?.LastSequence ?? 0;
				return new() { SessionId = SessionId, Finished = false, Openings = openings.Where(o => o.Sequence <= persisted).Select(Copy).ToList() };
			}
			return new() { SessionId = SessionId, Finished = run.Finished, Openings = openings.Select(Copy).ToList() };
		}

		private static DoorOpening Copy(DoorOpening o) => new() {
			Sequence = o.Sequence, DoorNumber = o.DoorNumber, Source = o.Source, RequestId = o.RequestId, Outcome = o.Outcome, AtUtc = o.AtUtc,
		};

		/// <summary>
		/// Vrata su možda otvorena posle <see cref="DoorOpenOutcomes.OpenConfirmed"/> ili <see cref="DoorOpenOutcomes.OutcomeUnknown"/>, a
		/// zatvorena tek kad kontroler javi zatvoreno. <see cref="DoorOpenOutcomes.ModuleUnavailable"/> i
		/// <see cref="DoorOpenOutcomes.NotStarted"/> nisu poslati, pa ne menjaju ranije stanje.
		/// </summary>
		private static void TrackPossiblyOpen(HashSet<int> possiblyOpen, int door, string outcome)
		{
			if (outcome is DoorOpenOutcomes.OpenConfirmed or DoorOpenOutcomes.OutcomeUnknown) {
				possiblyOpen.Add(door);
			}
			else if (outcome == DoorOpenOutcomes.OpenNotConfirmed) {
				possiblyOpen.Remove(door);
			}
		}

		/// <summary>
		/// Deo punog rezultata za jedan odgovor: upisi (otvaranja, greške modula i, uz <paramref name="includeDoorStates"/>,
		/// promene stanja vrata, zajedno po rednom broju) posle <paramref name="afterSequence"/>, najviše
		/// <see cref="RemoteServiceLimits.MaxEntriesPerResult"/>; zbirna polja cela. Bez <paramref name="includeDoorStates"/> stanje
		/// vrata se izbacuje pre podele na strane (Agent pre DoorStates ih ne broji), a <see cref="RemoteServiceResult.LastSequence"/>
		/// ostaje poslednji upis celog dnevnika. Upis van <see cref="RemoteServiceResult.LastSequence"/> (namera bez ishoda) se ne vraća.
		/// </summary>
		public static RemoteServiceResult Page(RemoteServiceResult full, int? afterSequence, bool includeDoorStates = false)
		{
			int after = afterSequence ?? 0;
			var entries = full.Openings.Select(o => (o.Sequence, Entry: (object)o))
				.Concat(full.ModuleErrors.Select(e => (e.Sequence, Entry: (object)e)))
				.Concat((includeDoorStates ? full.DoorStates ?? [] : []).Select(d => (d.Sequence, Entry: (object)d)))
				.Where(x => x.Sequence > after && x.Sequence <= full.LastSequence)
				.OrderBy(x => x.Sequence)
				.ToList();
			var page = entries.Take(RemoteServiceLimits.MaxEntriesPerResult).ToList();
			return new RemoteServiceResult {
				SessionId = full.SessionId,
				Kind = full.Kind,
				Phase = full.Phase,
				EndMode = full.EndMode,
				StartedAtUtc = full.StartedAtUtc,
				AuthenticatedAtUtc = full.AuthenticatedAtUtc,
				EndedAtUtc = full.EndedAtUtc,
				FailedAuthAttempts = full.FailedAuthAttempts,
				UnlockAttemptId = full.UnlockAttemptId,
				IgnoredDoors = full.IgnoredDoors,
				UnavailableModulesAtStart = full.UnavailableModulesAtStart,
				DoorsNotClosed = full.DoorsNotClosed,
				Openings = page.Select(x => x.Entry).OfType<DoorOpening>().ToList(),
				ModuleErrors = page.Select(x => x.Entry).OfType<ModuleError>().ToList(),
				DoorStates = includeDoorStates ? page.Select(x => x.Entry).OfType<DoorStateChange>().ToList() : null,
				DoorStatesBaselineAtUtc = includeDoorStates ? full.DoorStatesBaselineAtUtc : null,
				LastSequence = full.LastSequence,
				HasMore = entries.Count > page.Count,
			};
		}

		/// <summary>
		/// Oporavak zapisa sesije posle pada procesa (<see cref="AgentOperationJournal.Initialize"/>): sesija se završava kao
		/// <see cref="RemoteServiceEndModes.ProcessRestart"/>; namera bez ishoda postaje vidljiv upis
		/// <see cref="DoorOpenOutcomes.OutcomeUnknown"/>, a vrata čije poslednje poznato stanje (ishod otvaranja ili upis
		/// <see cref="RemoteServiceResult.DoorStates"/>) nije zatvoreno idu u <see cref="RemoteServiceResult.DoorsNotClosed"/>
		/// (stanje se ne čita). Ništa se ne ponavlja.
		/// </summary>
		public static AgentOperationRecord RecoverSessionRecord(AgentOperationRecord record)
		{
			var result = record.Result is { ValueKind: JsonValueKind.Object } json ? json.Deserialize<RemoteServiceResult>(AgentJson.Options) : null;
			if (result == null) {
				return record with { ResultCode = AgentResultCodes.OutcomeUnknown, Message = "Program kioska je prekinut usred servisne sesije; zapis sesije nema rezultat." };
			}
			if (string.IsNullOrEmpty(result.Kind)) {
				result.Kind = KindOf(record.Command);
			}
			result.DoorStates ??= [];
			int last = result.Openings.Select(o => o.Sequence).Concat(result.ModuleErrors.Select(e => e.Sequence))
				.Concat(result.DoorStates.Select(d => d.Sequence)).Append(result.LastSequence).Max();
			// Namera bez ishoda (komanda je možda otišla): stanje tih vrata postaje nepoznato, novim upisom pre kraja.
			var lastState = result.DoorStates.OrderBy(d => d.Sequence).GroupBy(d => d.DoorNumber).ToDictionary(g => g.Key, g => g.Last().State);
			foreach (var pending in result.Openings.Where(o => o.Sequence > result.LastSequence).OrderBy(o => o.Sequence)) {
				if (lastState.GetValueOrDefault(pending.DoorNumber) != DoorStateValues.Unknown) {
					lastState[pending.DoorNumber] = DoorStateValues.Unknown;
					result.DoorStates.Add(new DoorStateChange {
						Sequence = ++last, DoorNumber = pending.DoorNumber, State = DoorStateValues.Unknown, ReadAtUtc = record.UpdatedUtc,
					});
				}
			}
			// Poslednje poznato stanje po rednom broju: ishodi otvaranja (i namera bez ishoda) i upisi stanja vrata.
			var possiblyOpen = new HashSet<int>();
			var entries = result.Openings.Select(o => (o.Sequence, o.DoorNumber, Outcome: (string?)o.Outcome, State: (string?)null))
				.Concat(result.DoorStates.Select(d => (d.Sequence, d.DoorNumber, Outcome: (string?)null, State: (string?)d.State)));
			foreach (var entry in entries.OrderBy(e => e.Sequence)) {
				if (entry.Outcome != null) {
					TrackPossiblyOpen(possiblyOpen, entry.DoorNumber, entry.Outcome);
				}
				else if (entry.State == DoorStateValues.Closed) {
					possiblyOpen.Remove(entry.DoorNumber);
				}
				else {
					possiblyOpen.Add(entry.DoorNumber);
				}
			}
			result.Phase = RemoteServicePhases.Ended;
			result.EndMode = RemoteServiceEndModes.ProcessRestart;
			result.EndedAtUtc = record.UpdatedUtc;
			result.DoorsNotClosed = possiblyOpen.Order().ToList();
			result.LastSequence = last + 1;
			result.HasMore = false;
			if (record.StartPending) {
				// Workflow nije potvrdio početak pre prekida: ništa nije otvarano, a ne zna se da li je sesija počela.
				return record with {
					ResultCode = AgentResultCodes.OutcomeUnknown,
					Message = $"Program kioska je prekinut dok je {Describe(result.Kind).ToLowerInvariant()} počinjala; početak nije potvrđen.",
					Result = AgentJson.ToResult(result),
				};
			}
			return record with {
				ResultCode = AgentResultCodes.Completed,
				Message = "Program kioska je prekinut usred servisne sesije; sesija je zaključena pri sledećem startu.",
				Result = AgentJson.ToResult(result),
			};
		}

		/// <summary>Naziv vrste sesije za poruke Agentu i log („Servisna sesija“, „Pomoć kuriru“).</summary>
		public static string Describe(string kind) => kind == RemoteServiceKinds.CourierAssist ? "Pomoć kuriru" : "Servisna sesija";
	}
}
