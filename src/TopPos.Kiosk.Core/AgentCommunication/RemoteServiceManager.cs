using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.Workflow;
using TopPos.LockController;

namespace TopPos.Kiosk.AgentCommunication
{
	/// <summary>Veza servisne sesije sa workflow-om i hardverom kioska (u aplikaciji <see cref="WorkflowRemoteServiceHost"/>).</summary>
	public interface IRemoteServiceHost
	{
		/// <summary>Atomska rezervacija kiosk-a za sesiju (<see cref="KioskLeaseMode.WorkflowSession"/>, uloga Agent); null = zauzet.</summary>
		KioskLease? TryReserve(string source);

		/// <summary>Oslobađa rezervaciju koja nije počela.</summary>
		void Release(KioskLease lease);

		/// <summary>Triger <see cref="WorkflowTrigger.RemoteServiceStarted"/>; true kad je mašina ušla u <see cref="WorkflowState.RemoteService"/>.</summary>
		Task<bool> StartAsync(KioskLease lease, RemoteServiceSession session);

		/// <summary>Triger <see cref="WorkflowTrigger.RemoteServiceEnded"/> za sesiju te rezervacije; ne čeka.</summary>
		void End(KioskLease lease);

		/// <summary>Moduli koje DoorWatcher vidi kao nedostupne.</summary>
		IReadOnlyList<int> GetUnavailableModules();

		/// <summary>Stanje vrata iz poslednjeg kruga DoorWatcher-a (početak <see cref="RemoteServiceResult.DoorStates"/>); null = nema očitavanja.</summary>
		DoorStatesSnapshot? GetDoorStates() => null;

		/// <summary>
		/// Sesija je poslala komandu otvaranja: stanje tih vrata u snimku DoorWatcher-a (početak sledeće sesije) je nepoznato.
		/// Prethodno stanje za prijavu serveru se ne dira, pa razlika posle sesije (i „modul ne odgovara“) stiže do servera.
		/// </summary>
		void InvalidateDoorState(int doorNumber) { }

		/// <summary>Čeka da se završi provera DoorWatcher-a koja je bila u toku.</summary>
		Task PauseDoorWatcherAsync();
	}

	/// <summary>Podešavanja kioska za servisne sesije.</summary>
	public sealed record RemoteServiceSettings
	{
		public required int LockerBoxCount { get; init; }

		/// <summary>2,5 s na serijskom kontroleru (kao <c>TopPos.Technician</c>), nula za NCU.</summary>
		public TimeSpan CommandGap { get; init; }

		public TimeSpan? ReceiveTimeout { get; init; }

		public TimeSpan? DeadlineCheckInterval { get; init; } = TimeSpan.FromSeconds(1);

		/// <summary>Najmanji razmak dva čitanja istog modula pri praćenju vrata u sesiji; <c>null</c> = vrata se ne prate.</summary>
		public TimeSpan? DoorScanInterval { get; init; }

		/// <summary><c>Locker.ServiceDoorNumber</c>: pomoć kuriru ih ne otvara; 0 = paketomat nema servisna vrata.</summary>
		public int ServiceDoorNumber { get; init; }

		/// <summary>Razmak magistrale po tipu kontrolera.</summary>
		public static TimeSpan CommandGapFor(string controllerType)
			=> controllerType is LockControllerTypes.Serial or LockControllerTypes.SerialDailyExpress ? TimeSpan.FromSeconds(2.5) : TimeSpan.Zero;
	}

	/// <summary>
	/// Servisne sesije kiosk-a (najviše jedna u isto vreme, bilo koje vrste: <see cref="RemoteServiceKinds"/>): početak,
	/// otvaranje i kraj iz portala, ponovljeni zahtevi iz dnevnika i rezultati za <see cref="AgentCommands.GetCommandResult"/>.
	/// Servisna sesija i pomoć kuriru se razlikuju samo po početku (<see cref="Begin"/>, <see cref="BeginCourierAssist"/>);
	/// ostale komande prepoznaju sesiju po ID-u, bez obzira na vrstu. Handleri komandi su tanki adapteri oko ove klase;
	/// stranica sesije radi direktno sa <see cref="RemoteServiceSession"/>.
	///
	/// Metode komandi se pozivaju pod lock-om dispatcher-a: odluka (provere, rezervacija, upis u memoriju dnevnika) je
	/// sinhrona, a posao koji čeka disk, workflow ili kontroler ide u odložen odgovor (<see cref="AgentCommandResult.Pending"/>).
	/// </summary>
	public sealed class RemoteServiceManager
	{
		private readonly AgentOperationJournal _journal;
		private readonly KioskStatusSource _status;
		private readonly ILockControllerClient _controller;
		private readonly IRemoteServiceHost _host;
		private readonly RemoteServiceSettings _settings;
		private readonly ILogger? _logger;
		private readonly TimeProvider _timeProvider;
		private readonly Func<TimeSpan, Task>? _delay;

		private readonly Lock _lock = new();
		private RemoteServiceSession? _current;
		private Task<AgentCommandResult>? _starting;

		/// <param name="delay">Čekanje razmaka magistrale (testovi); podrazumevano stvarno čekanje.</param>
		public RemoteServiceManager(AgentOperationJournal journal, KioskStatusSource status, ILockControllerClient controller, IRemoteServiceHost host,
									RemoteServiceSettings settings, ILogger? logger, TimeProvider? timeProvider = null, Func<TimeSpan, Task>? delay = null)
		{
			_journal = journal;
			_status = status;
			_controller = controller;
			_host = host;
			_settings = settings;
			_logger = logger;
			_timeProvider = timeProvider ?? TimeProvider.System;
			_delay = delay;
		}

		/// <summary>Oporavak zapisa posle pada procesa, za <see cref="AgentOperationJournal.Initialize"/>.</summary>
		public static IReadOnlyDictionary<string, Func<AgentOperationRecord, AgentOperationRecord>> Recoverers { get; }
			= new Dictionary<string, Func<AgentOperationRecord, AgentOperationRecord>> {
				[AgentCommands.BeginRemoteService] = RemoteServiceSession.RecoverSessionRecord,
				[AgentCommands.BeginCourierAssist] = RemoteServiceSession.RecoverSessionRecord,
				[AgentCommands.ServiceUnlockResult] = RemoteServiceSession.RecoverSessionRecord,
			};

		/// <summary>Sesija koja traje (i dok se završava), ili null.</summary>
		public RemoteServiceSession? Current {
			get { lock (_lock) { return _current; } }
		}

		/// <summary>
		/// Sesija sa zadatim ID-om dok kraj nije upisan i objavljen (<see cref="RemoteServiceSession.IsEndSettled"/>); null za
		/// nepoznatu ili završenu. Dok se kraj upisuje, Agent vidi poslednje upisano stanje.
		/// </summary>
		public RemoteServiceSession? Find(string sessionId)
		{
			lock (_lock) {
				return _current is { } session && session.SessionId == sessionId && !session.IsEndSettled ? session : null;
			}
		}

		// ─── BeginRemoteService ────────────────────────────────────────────────

		/// <summary>
		/// Proverava raspored: null kad je ispravan, inače poruka za <see cref="AgentResultCodes.InvalidDoor"/>. Vrata iznad
		/// <paramref name="lockerBoxCount"/> se izbacuju (<paramref name="ignoredDoors"/>).
		/// </summary>
		public static string? ValidateLayout(IReadOnlyList<LayoutBox> layout, int lockerBoxCount, out List<LayoutBox> kept, out List<int> ignoredDoors)
		{
			kept = [];
			ignoredDoors = [];
			if (layout.Count == 0) {
				return "Raspored je prazan.";
			}
			// JSON null kao stavka niza: deserijalizacija ga propušta.
			if (layout.Any(b => b is null)) {
				return "Raspored ima praznu stavku (null).";
			}
			var bad = layout.Where(b => b.DoorNumber <= 0 || b.Column <= 0 || b.Row <= 0).Select(b => b.DoorNumber).ToList();
			if (bad.Count > 0) {
				return $"Raspored ima vrata, vertikalu ili red manji od 1 (vrata {string.Join(", ", bad)}).";
			}
			var sizes = layout.Where(b => !BoxSizes.All.Contains(b.Size, StringComparer.Ordinal)).Select(b => b.DoorNumber).ToList();
			if (sizes.Count > 0) {
				return $"Veličina mora biti {string.Join("/", BoxSizes.All)} (vrata {string.Join(", ", sizes)}).";
			}
			var repeated = layout.GroupBy(b => b.DoorNumber).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
			if (repeated.Count > 0) {
				return $"Vrata se ponavljaju u rasporedu: {string.Join(", ", repeated)}.";
			}
			kept = layout.Where(b => b.DoorNumber <= lockerBoxCount).ToList();
			ignoredDoors = layout.Where(b => b.DoorNumber > lockerBoxCount).Select(b => b.DoorNumber).Order().ToList();
			return null;
		}

		/// <summary>Otisak sadržaja za log i dnevnik: raspored i kod samo kao heš (dnevnik ne čuva kod).</summary>
		public static string DescribeBegin(BeginRemoteServicePayload payload)
			=> $"idle={payload.IdleTimeoutSeconds} s, raspored={payload.Layout?.Count ?? 0} poz. ({Hash(JsonSerializer.Serialize(payload.Layout, AgentJson.Options))}), " +
			   $"kod={Hash(payload.PresenceCode)}";

		public AgentCommandResult Begin(string sessionId, BeginRemoteServicePayload payload, string fingerprint)
		{
			if (KioskReadiness.Rejection(_status.Current) is { } rejection) {
				return rejection;
			}
			if (ValidateLayout(payload.Layout!, _settings.LockerBoxCount, out var layout, out var ignoredDoors) is { } layoutError) {
				return new(AgentResultCodes.InvalidDoor, layoutError);
			}
			return BeginSession(RemoteServiceKinds.RemoteService, sessionId, payload.PresenceCode, payload.IdleTimeoutSeconds, layout, ignoredDoors, fingerprint);
		}

		/// <summary><see cref="AgentCommands.BeginCourierAssist"/>: isti uslovi i tok kao servisna sesija, bez rasporeda.</summary>
		public AgentCommandResult BeginCourierAssist(string sessionId, BeginCourierAssistPayload payload, string fingerprint)
		{
			if (KioskReadiness.Rejection(_status.Current) is { } rejection) {
				return rejection;
			}
			return BeginSession(RemoteServiceKinds.CourierAssist, sessionId, payload.PresenceCode, payload.IdleTimeoutSeconds, [], [], fingerprint);
		}

		/// <summary>
		/// Servisna sesija otključana servisnim ključem (<see cref="RemoteServiceKinds.LocalService"/>, posle
		/// <see cref="ServiceUnlockResults.Ok"/>): <c>sessionId</c> pravi kiosk, bez koda prisutnosti. Raspored prolazi istu proveru
		/// kao kod <see cref="Begin"/>; bez njega (ili neispravan) ekran nudi unos broja vrata. Ishod je odgovor Agentu na
		/// <see cref="AgentCommands.ServiceUnlockResult"/>. Poziva se van lock-a dispatcher-a: sudija između istovremenih
		/// početaka je rezervacija kiosk-a.
		/// </summary>
		public AgentCommandResult BeginLocalService(string unlockAttemptId, IReadOnlyList<LayoutBox>? layout, int idleTimeoutSeconds,
													Func<bool>? tryCommitStart = null)
		{
			if (KioskReadiness.Rejection(_status.Current) is { } rejection) {
				return rejection;
			}
			if (_journal.TryGet(unlockAttemptId, out _)) {
				return new(AgentResultCodes.DuplicateConflict, $"Pokušaj {unlockAttemptId} je već pokrenuo servisnu sesiju.");
			}
			List<LayoutBox> kept = [];
			List<int> ignoredDoors = [];
			if (layout is { Count: > 0 } && ValidateLayout(layout, _settings.LockerBoxCount, out kept, out ignoredDoors) is { } layoutError) {
				_logger?.LogWarning($"{nameof(RemoteServiceManager)}: raspored uz servisni ključ (pokušaj {unlockAttemptId}) nije ispravan ({layoutError}); ekran nudi unos broja vrata.");
				kept = [];
				ignoredDoors = [];
			}
			var idle = Math.Clamp(idleTimeoutSeconds, RemoteServiceLimits.MinIdleTimeoutSeconds, RemoteServiceLimits.MaxIdleTimeoutSeconds);
			// SessionId = AttemptId (dogovor sa ServiceAgent-om 27.12.2026): Agent koji izgubi odgovor na Ok i dalje zna requestId
			// za GetCommandResult, i kad se sesija završi pre nove pretplate. Jedan pokušaj daje najviše jednu sesiju.
			return BeginSession(RemoteServiceKinds.LocalService, unlockAttemptId, "", idle, kept, ignoredDoors,
								fingerprint: $"ključ, pokušaj {unlockAttemptId}", unlockAttemptId, tryCommitStart);
		}

		/// <summary>Otisak sadržaja za log i dnevnik: kod samo kao heš (dnevnik ne čuva kod).</summary>
		public static string DescribeBegin(BeginCourierAssistPayload payload)
			=> $"idle={payload.IdleTimeoutSeconds} s, kod={Hash(payload.PresenceCode)}";

		// Rezervacija kiosk-a je jedini sudija između istovremenih početaka (servisna sesija, pomoć kuriru, preuzimanje): prvi
		// dobija kiosk, ostali Busy.
		private AgentCommandResult BeginSession(string kind, string sessionId, string presenceCode, int idleTimeoutSeconds,
												IReadOnlyList<LayoutBox> layout, IReadOnlyList<int> ignoredDoors, string fingerprint,
												string? unlockAttemptId = null, Func<bool>? tryCommitStart = null)
		{
			var lease = _host.TryReserve($"Agent {RemoteServiceSession.StartCommandOf(kind)} ({sessionId})");
			if (lease == null) {
				var status = _status.Current;
				return KioskReadiness.Rejection(status)
					?? new(AgentResultCodes.Busy, $"Kiosk je zauzet: {status.WorkflowState}, vlasnik {KioskReadiness.DescribeRole(status.Role)}.");
			}
			var options = new RemoteServiceSessionOptions {
				SessionId = sessionId,
				Kind = kind,
				PresenceCode = presenceCode,
				IdleTimeout = TimeSpan.FromSeconds(idleTimeoutSeconds),
				LockerBoxCount = _settings.LockerBoxCount,
				Layout = layout,
				IgnoredDoors = ignoredDoors,
				UnavailableModulesAtStart = _host.GetUnavailableModules(),
				CommandGap = _settings.CommandGap,
				ReceiveTimeout = _settings.ReceiveTimeout,
				Fingerprint = fingerprint,
				DeadlineCheckInterval = _settings.DeadlineCheckInterval,
				DoorStatesBaseline = _host.GetDoorStates(),
				DoorScanInterval = _settings.DoorScanInterval,
				ServiceDoorNumber = _settings.ServiceDoorNumber,
				UnlockAttemptId = unlockAttemptId,
				TryCommitStart = tryCommitStart,
			};
			var session = new RemoteServiceSession(options, _controller, _journal, _status, _logger, _timeProvider,
													_host.PauseDoorWatcherAsync, _delay, onEnded: ended => OnEnded(ended, lease),
													invalidateDoorWatcher: _host.InvalidateDoorState);
			// Sesija i njen početak se objavljuju zajedno: kraj koji stigne odmah (sesija na ključ počinje van lock-a dispatcher-a)
			// uvek vidi početak u toku i čeka ga.
			var starting = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
			lock (_lock) {
				_current = session;
				_starting = starting.Task;
			}
			// Zapis sesije je u memoriji dnevnika pre povratka (ponovljen zahtev ga nalazi); upis na disk ide van ove niti.
			_ = CompleteStartAsync(StartAsync(session, lease), starting);
			return AgentCommandResult.Deferred(starting.Task);
		}

		/// <summary>
		/// Ponovljen početak (<paramref name="command"/>: <see cref="AgentCommands.BeginRemoteService"/> ili
		/// <see cref="AgentCommands.BeginCourierAssist"/>): tekuće stanje sesije iz memorije ili dnevnika. ID sesije druge vrste →
		/// <see cref="AgentResultCodes.DuplicateConflict"/>.
		/// </summary>
		public AgentCommandResult? RepeatBegin(string sessionId, string command, string fingerprint)
		{
			if (!_journal.TryGet(sessionId, out var record)) {
				return null;
			}
			if (record.Command != command || record.Fingerprint != fingerprint) {
				return new(AgentResultCodes.DuplicateConflict, "Isti RequestId je već prihvaćen sa drugačijim sadržajem.");
			}
			lock (_lock) {
				if (_current?.SessionId == sessionId && _starting is { IsCompleted: false } starting) {
					return AgentCommandResult.Deferred(starting);
				}
			}
			var already = $"{RemoteServiceSession.Describe(RemoteServiceSession.KindOf(command))} je već počela.";
			if (Find(sessionId) is { } live) {
				return Completed(live.GetResult(), already);
			}
			// Početak se mogao završiti (i biti odbijen) između prvog čitanja i provere iznad: sesija upisuje konačan zapis u
			// memoriju dnevnika pre nego što se skloni iz _current/_starting, pa ponovno čitanje daje konačan ishod, ne InProgress.
			if (!_journal.TryGet(sessionId, out record)) {
				return null;
			}
			return record.ResultCode is AgentResultCodes.InProgress or AgentResultCodes.Completed
				? Completed(ReadSessionResult(record, afterSequence: null), already)
				: new(record.ResultCode, record.Message);
		}

		private static async Task CompleteStartAsync(Task<AgentCommandResult> start, TaskCompletionSource<AgentCommandResult> starting)
		{
			try {
				starting.TrySetResult(await start.ConfigureAwait(false));
			}
			catch (Exception ex) {
				starting.TrySetException(ex);
			}
		}

		private async Task<AgentCommandResult> StartAsync(RemoteServiceSession session, KioskLease lease)
		{
			if (!await session.StartAsync().ConfigureAwait(false)) {
				_status.ClearOperation(session.SessionId);
				if (_journal.TryGet(session.SessionId, out var record)) {
					await _journal.SaveAsync(record with { ResultCode = AgentResultCodes.InternalError, Message = "Dnevnik operacija nije dostupan; sesija nije počela." })
								  .ConfigureAwait(false);
				}
				session.Dispose();
				_host.Release(lease);
				ClearCurrent(session);
				return new(AgentResultCodes.InternalError, $"Dnevnik operacija nije dostupan; {Lower(session.Kind)} nije počela.");
			}
			if (!await _host.StartAsync(lease, session).ConfigureAwait(false)) {
				_logger?.LogWarning($"{nameof(RemoteServiceManager)}: sesija {session.SessionId} nije ušla u workflow; završava se kao {RemoteServiceEndModes.PortalCancelled}.");
				// Jedini završni zapis nosi Busy: ponovljen početak i GetCommandResult dobijaju isto odbijanje, ne „već je počela".
				// Kraj nije upisan na disk → InternalError, kao kad dnevnik nije dostupan na početku; sesija ga upisuje u memoriju
				// dnevnika pre objave kraja.
				AgentCommandResult busy = session.IsStartDeclined
					? new(AgentResultCodes.InternalError, ServiceUnlockOutcome.StartTimeoutMessage)
					: new(AgentResultCodes.Busy, $"Kiosk je u međuvremenu zauzet; {Lower(session.Kind)} nije počela.");
				AgentCommandResult failed = new(AgentResultCodes.InternalError, $"Dnevnik operacija nije dostupan; {Lower(session.Kind)} nije počela.");
				bool saved = await session.AbortStartAsync((busy.ResultCode, busy.Message!), (failed.ResultCode, failed.Message!)).ConfigureAwait(false);
				return saved ? busy : failed;
			}
			if (!await session.MarkWorkflowEnteredAsync().ConfigureAwait(false)) {
				// Bez upisane potvrde posle pada bi zapis značio „nije potvrđena“ (OutcomeUnknown), pa Agent ne sme dobiti „počela“.
				_logger?.LogError($"{nameof(RemoteServiceManager)}: potvrda početka sesije {session.SessionId} nije upisana u dnevnik; sesija se završava.");
				AgentCommandResult notConfirmed = new(AgentResultCodes.InternalError, $"Dnevnik operacija nije dostupan; {Lower(session.Kind)} nije počela.");
				await session.FailStartAsync((notConfirmed.ResultCode, notConfirmed.Message!)).ConfigureAwait(false);
				return notConfirmed;
			}
			session.StartDoorScan();
			var result = session.GetResult();
			var notes = new List<string>();
			if (result.UnavailableModulesAtStart.Count > 0) {
				notes.Add($"nedostupni moduli: {string.Join(", ", result.UnavailableModulesAtStart)}");
			}
			if (result.IgnoredDoors.Count > 0) {
				notes.Add($"vrata kojih na kiosku nema (izbačena iz rasporeda): {string.Join(", ", result.IgnoredDoors)}");
			}
			var started = session.IsCourierAssist ? "Pomoć kuriru je počela; čeka se prijava kurira"
						: session.IsLocalService ? "Servisna sesija otključana ključem je počela"
						: "Servisna sesija je počela; čeka se prijava servisera";
			return Completed(result, notes.Count == 0 ? $"{started}." : $"{started} ({string.Join("; ", notes)}).");
		}

		private static string Lower(string kind) => kind == RemoteServiceKinds.CourierAssist ? "pomoć kuriru" : "servisna sesija";

		private void OnEnded(RemoteServiceSession session, KioskLease lease)
		{
			session.Dispose();
			_host.End(lease);
			ClearCurrent(session);
		}

		private void ClearCurrent(RemoteServiceSession session)
		{
			lock (_lock) {
				if (_current == session) {
					_current = null;
					_starting = null;
				}
			}
		}

		// ─── OpenDoors ─────────────────────────────────────────────────────────

		public AgentCommandResult OpenDoors(string requestId, OpenDoorsPayload payload, string fingerprint)
		{
			if (_status.Current.Lifecycle == KioskLifecycles.ShuttingDown) {
				return new(AgentResultCodes.ShuttingDown, "Kiosk se gasi.");
			}
			if (Find(payload.SessionId) is not { } session) {
				// Završena pomoć kuriru: pravila zahteva se proveravaju kao u živoj sesiji (CourierAssist.md: InvalidRequest i
				// ServiceDoorNotAllowed i posle kraja). Odbijen početak (Busy, InternalError) nije bio sesija: NoServiceSession.
				if (_journal.TryGet(payload.SessionId, out var ended) && ended.Command == AgentCommands.BeginCourierAssist
					&& ended.ResultCode == AgentResultCodes.Completed
					&& RemoteServiceSession.CourierAssistRejection(payload.DoorNumbers, payload.All, DoorOpenSources.Portal,
																   _settings.ServiceDoorNumber) is { } rejection) {
					_logger?.LogWarning($"{nameof(RemoteServiceManager)}: otvaranje {requestId} u završenoj pomoći kuriru {payload.SessionId} odbijeno: {rejection.Message}");
					return new(rejection.ResultCode, rejection.Message);
				}
				return new(AgentResultCodes.NoServiceSession, "Servisna sesija ne postoji ili je završena.");
			}
			if (session.IsLocalService && !session.IsStartConfirmed) {
				// Sesija na ključ je aktivna od početka; dok workflow ne prihvati početak (može da ga odbije), kontroler se ne dira.
				return new(AgentResultCodes.NotReady, "Servisna sesija još počinje.");
			}
			var start = session.StartOpenDoorsAsync(payload.DoorNumbers, payload.All, DoorOpenSources.Portal, requestId, fingerprint);
			return AgentCommandResult.Deferred(MapOpenDoorsStart(session, requestId, start));
		}

		private static async Task<AgentCommandResult> MapOpenDoorsStart(RemoteServiceSession session, string requestId, Task<OpenDoorsStart> start)
		{
			var started = await start.ConfigureAwait(false);
			if (started.ResultCode != AgentResultCodes.InProgress) {
				return new(started.ResultCode, started.Message);
			}
			return new(AgentResultCodes.InProgress, "Otvaranje je počelo.") { Result = ToResult(session.GetOpenDoorsResult(requestId)) };
		}

		/// <summary>Ponovljen <see cref="AgentCommands.OpenDoors"/>: ishod iz dnevnika, bez novog otvaranja.</summary>
		public AgentCommandResult? RepeatOpenDoors(string requestId, string fingerprint)
		{
			if (!_journal.TryGet(requestId, out var record)) {
				return null;
			}
			if (record.Command != AgentCommands.OpenDoors || record.Fingerprint != fingerprint) {
				return new(AgentResultCodes.DuplicateConflict, "Isti RequestId je već prihvaćen sa drugačijim sadržajem.");
			}
			return OpenDoorsResultOf(record, "Otvaranje je već primljeno.");
		}

		// ─── EndRemoteService ──────────────────────────────────────────────────

		/// <summary>
		/// Kraj iz portala. Za sesiju koja je već završena (bilo kojim načinom) vraća njen konačni rezultat, pa je ponovljen
		/// zahtev bezbedan; nepoznat ID → <see cref="AgentResultCodes.NoServiceSession"/>.
		/// </summary>
		public AgentCommandResult End(string sessionId)
		{
			// Sesija koja još počinje (upis zapisa, ulazak u workflow) završava se tek kad početak završi: inače bi rezervacija
			// ostala neaktivna, triger kraja bi se odbacio, a zakasneli početak bi uveo mašinu u RemoteService bez sesije.
			Task<AgentCommandResult>? starting;
			lock (_lock) {
				starting = _current?.SessionId == sessionId && _starting is { IsCompleted: false } pending ? pending : null;
			}
			if (starting != null) {
				return AgentCommandResult.Deferred(EndAfterStartAsync(sessionId, starting));
			}
			if (Find(sessionId) is { } session) {
				return AgentCommandResult.Deferred(MapEnd(session.EndFromPortalAsync()));
			}
			if (_journal.TryGet(sessionId, out var record) && RemoteServiceSession.IsStartCommand(record.Command) && record.IsFinished
				&& record.ResultCode == AgentResultCodes.Completed) {
				return Completed(ReadSessionResult(record, afterSequence: null),
								 $"{RemoteServiceSession.Describe(RemoteServiceSession.KindOf(record.Command))} je već završena.");
			}
			return new(AgentResultCodes.NoServiceSession, "Servisna sesija ne postoji ili je završena.");
		}

		private async Task<AgentCommandResult> EndAfterStartAsync(string sessionId, Task<AgentCommandResult> starting)
		{
			try {
				await starting.ConfigureAwait(false);
			}
			catch (Exception ex) {
				_logger?.LogError(ex, $"{nameof(RemoteServiceManager)}: početak sesije {sessionId} nije završen; kraj se odlučuje po zapisu.");
			}
			var end = End(sessionId);
			return end.Pending is { } pending ? await pending.ConfigureAwait(false) : end;
		}

		private static async Task<AgentCommandResult> MapEnd(Task<(string ResultCode, RemoteServiceResult? Result)> end)
		{
			var (code, result) = await end.ConfigureAwait(false);
			return code == AgentResultCodes.Busy
				? new(AgentResultCodes.Busy, "Otvaranje je u toku; sesija se završava posle njega.")
				: Completed(result!, $"{RemoteServiceSession.Describe(result!.Kind)} je završena ({result.EndMode}).");
		}

		// ─── GetCommandResult ──────────────────────────────────────────────────

		/// <summary>Ishod ranije komande iz dnevnika; za sesiju i otvaranje koji traju — iz memorije, uz dosadašnji deo.</summary>
		/// <param name="includeDoorStates"><see cref="GetCommandResultPayload.IncludeDoorStates"/>.</param>
		public AgentCommandResult GetCommandResult(string requestId, int? afterSequence, bool includeDoorStates = false)
		{
			// Živa sesija pre zapisa: kad je kraj objavljen (Find null), zapis u dnevniku je konačan, pa se čita tek posle provere.
			// Sesija koju workflow nije prihvatio nema rezultat za Agenta: dok početak traje InProgress (pitaj ponovo).
			if (Find(requestId) is { } live) {
				return live.IsStartConfirmed
					? new(AgentResultCodes.InProgress, null) { Result = ToResult(live.GetResult(afterSequence, includeDoorStates)) }
					: new(AgentResultCodes.InProgress, $"{RemoteServiceSession.Describe(live.Kind)} još počinje.");
			}
			if (!_journal.TryGet(requestId, out var record)) {
				return OpeningFromSessionRecords(requestId)
					?? new(AgentResultCodes.ResultNotFound, "Kiosk nema zapis o ovom zahtevu (zapisi se čuvaju 7 dana).");
			}
			switch (record.Command) {
				case AgentCommands.BeginRemoteService:
				case AgentCommands.BeginCourierAssist:
				case AgentCommands.ServiceUnlockResult:
					// Odbijen ili posle restarta nepotvrđen početak: samo konačan kod (Agent ne sme da prati sesiju koja nije počela).
					if (record.StartPending) {
						return new(record.IsFinished ? record.ResultCode : AgentResultCodes.InProgress, record.Message);
					}
					return new(record.ResultCode, record.Message) { Result = ToResult(ReadSessionResult(record, afterSequence, includeDoorStates: includeDoorStates)) };
				case AgentCommands.OpenDoors:
					return OpenDoorsResultOf(record, record.Message);
				default:
					return new(record.ResultCode, record.Message) { Result = record.Result };
			}
		}

		/// <summary>
		/// Otvaranje čiji zapis nije stigao na disk pre prekida programa (namera i ishodi jesu, u zapisu sesije): ishod je
		/// <see cref="AgentResultCodes.OutcomeUnknown"/>, kao za otvaranje prekinuto restartom; null kad ga nema ni u jednoj sesiji.
		/// </summary>
		private AgentCommandResult? OpeningFromSessionRecords(string requestId)
		{
			foreach (var session in _journal.FindAll(r => RemoteServiceSession.IsStartCommand(r.Command) && r.IsFinished)) {
				if (OpeningsInSession(session, requestId) is { Count: > 0 } openings) {
					return new(AgentResultCodes.OutcomeUnknown, "Zapis otvaranja nije upisan pre prekida programa; ishodi vrata su iz zapisa sesije.") {
						Result = ToResult(new OpenDoorsResult { SessionId = session.RequestId, Finished = false, Openings = openings }),
					};
				}
			}
			return null;
		}

		// Ishodi otvaranja requestId iz zapisa sesije; null kad zapis nije čitljiv (oštećen rezultat, null umesto niza ili stavke
		// se preskače i ne sme da zaustavi upit).
		private List<DoorOpening>? OpeningsInSession(AgentOperationRecord session, string requestId)
		{
			try {
				var result = ReadSessionResult(session, afterSequence: null, page: false);
				return (result?.Openings ?? []).Where(o => o is not null && o.RequestId == requestId).OrderBy(o => o.Sequence).ToList();
			}
			catch (Exception ex) when (ex is JsonException or NotSupportedException) {
				_logger?.LogWarning($"{nameof(RemoteServiceManager)}: rezultat sesije {session.RequestId} nije čitljiv ({ex.Message}); preskače se.");
				return null;
			}
		}

		private AgentCommandResult OpenDoorsResultOf(AgentOperationRecord record, string? message)
		{
			var stored = ReadOpenDoorsResult(record);
			if (stored != null && Find(stored.SessionId) is { } live && live.GetOpenDoorsResult(record.RequestId) is { } current) {
				return new(current.Finished ? AgentResultCodes.Completed : AgentResultCodes.InProgress, message) { Result = ToResult(current) };
			}
			// Sesija nije živa: zapis se čita ponovo, jer ga je kraj sesije možda upravo zaključio (OutcomeUnknown).
			if (_journal.TryGet(record.RequestId, out var latest) && !ReferenceEquals(latest, record)) {
				record = latest;
				stored = ReadOpenDoorsResult(record);
			}
			// Prekinuto restartom: zapis otvaranja nema upise, a sesija ih ima (namera se upisuje u zapis sesije).
			// Ishodi iz verzije zapisa sesije koja je na disku: posle restarta odgovor mora biti isti (ishod koji nije upisan bi
			// posle pada postao namera, OutcomeUnknown).
			if (stored != null && !stored.Finished
				&& (_journal.TryGetOnDisk(stored.SessionId, out var sessionRecord) || _journal.TryGet(stored.SessionId, out sessionRecord))
				&& OpeningsInSession(sessionRecord, record.RequestId) is { } fromSession) {
				stored.Openings = fromSession;
			}
			return new(record.ResultCode, message ?? record.Message) { Result = ToResult(stored) };
		}

		private static OpenDoorsResult? ReadOpenDoorsResult(AgentOperationRecord record)
			=> record.Result is { ValueKind: JsonValueKind.Object } json ? json.Deserialize<OpenDoorsResult>(AgentJson.Options) : null;

		// ─── pomoćno ───────────────────────────────────────────────────────────

		// Zapis pre polja Kind (izdanja pre pomoći kuriru) dobija vrstu po početnoj komandi.
		private static RemoteServiceResult? ReadSessionResult(AgentOperationRecord record, int? afterSequence, bool page = true, bool includeDoorStates = false)
		{
			var full = record.Result is { ValueKind: JsonValueKind.Object } json ? json.Deserialize<RemoteServiceResult>(AgentJson.Options) : null;
			if (full != null && string.IsNullOrEmpty(full.Kind)) {
				full.Kind = RemoteServiceSession.KindOf(record.Command);
			}
			if (full != null) {
				// Oštećen zapis (null umesto niza ili stavke): upit ne sme trajno da padne (NotReady), ispravne stavke ostaju.
				full.Openings = (full.Openings ?? []).Where(o => o is not null).ToList();
				full.ModuleErrors = (full.ModuleErrors ?? []).Where(e => e is not null).ToList();
				full.DoorStates = full.DoorStates?.Where(d => d is not null).ToList();
			}
			return full == null || !page ? full : RemoteServiceSession.Page(full, afterSequence, includeDoorStates);
		}

		private static AgentCommandResult Completed(RemoteServiceResult? result, string message)
			=> new(AgentResultCodes.Completed, message) { Result = ToResult(result) };

		private static JsonElement? ToResult<T>(T? result) where T : class => result == null ? null : AgentJson.ToResult(result);

		private static string Hash(string? text)
			=> Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? "")), 0, 8).ToLowerInvariant();
	}

	/// <summary>
	/// <see cref="IRemoteServiceHost"/> nad workflow-om aplikacije: rezervacija kroz koordinatora, ulazak i izlazak iz
	/// <see cref="WorkflowState.RemoteService"/> kroz red trigera.
	/// </summary>
	public sealed class WorkflowRemoteServiceHost : IRemoteServiceHost
	{
		// Triger čeka u redu iza trigera koji je već bio u toku (npr. Reset posle promene operativnosti); duže od ovoga je kvar.
		private static readonly TimeSpan __startTimeout = TimeSpan.FromSeconds(10);

		private readonly WorkflowMachine _machine;
		private readonly KioskOperationCoordinator _coordinator;
		private readonly Func<IReadOnlyList<int>> _unavailableModules;
		private readonly Func<DoorStatesSnapshot?>? _doorStates;
		private readonly Action<int>? _invalidateDoorStatus;
		private readonly Func<Task> _pauseDoorWatcher;
		private readonly ILogger? _logger;
		private readonly Lock _lock = new();
		private (RemoteServiceSession Session, TaskCompletionSource<bool> Entered)? _pending;

		/// <param name="showSession">OnEntry stanja <see cref="WorkflowState.RemoteService"/>: prikaz stranice sesije.</param>
		/// <param name="doorStates">Snimak stanja vrata DoorWatcher-a (<see cref="GetDoorStates"/>).</param>
		/// <param name="invalidateDoorStatus">DoorWatcher.InvalidateDoorStateSnapshot (<see cref="InvalidateDoorState"/>).</param>
		public WorkflowRemoteServiceHost(WorkflowMachine machine, KioskOperationCoordinator coordinator, Func<IReadOnlyList<int>> unavailableModules,
										 Func<Task> pauseDoorWatcher, ILogger? logger, Func<RemoteServiceSession, ValueTask>? showSession = null,
										 Func<DoorStatesSnapshot?>? doorStates = null, Action<int>? invalidateDoorStatus = null)
		{
			_doorStates = doorStates;
			_invalidateDoorStatus = invalidateDoorStatus;
			_machine = machine;
			_coordinator = coordinator;
			_unavailableModules = unavailableModules;
			_pauseDoorWatcher = pauseDoorWatcher;
			_logger = logger;
			machine.OnEntryFrom(WorkflowState.RemoteService, machine.RemoteServiceStarted, async sessionId => {
				(RemoteServiceSession Session, TaskCompletionSource<bool> Entered)? entering;
				lock (_lock) {
					entering = _pending is { } pending && pending.Session.SessionId == sessionId ? pending : null;
				}
				if (entering is not { } current) {
					_logger?.LogError($"{nameof(WorkflowRemoteServiceHost)}: ulazak u {WorkflowState.RemoteService} bez sesije {sessionId}.");
					return;
				}
				try {
					if (showSession != null) {
						await showSession(current.Session).ConfigureAwait(false);
					}
				}
				finally {
					current.Entered.TrySetResult(true);
				}
			});
		}

		public KioskLease? TryReserve(string source)
			=> _coordinator.TryBegin(_machine, KioskLeaseMode.WorkflowSession, WorkflowStatusRules.AgentRole, source);

		public void Release(KioskLease lease) => _coordinator.ReleaseIfReserved(lease);

		public async Task<bool> StartAsync(KioskLease lease, RemoteServiceSession session)
		{
			var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			lock (_lock) {
				_pending = (session, entered);
			}
			try {
				// Rok za početak (servisni ključ) se proverava u guard-u, pod istim zaključavanjem kao prelaz: sesija ne ulazi u workflow
				// posle trenutka kad je Agent dobio neuspeh, a posle ulaska neuspeh više ne može da mu se pošalje.
				await _machine.FireGuardedAsync(() => _coordinator.IsReserved(lease) && session.TryCommitStart(), _machine.RemoteServiceStarted, session.SessionId,
												onRejected: () => {
													_coordinator.ReleaseIfReserved(lease);
													entered.TrySetResult(false);
												}).ConfigureAwait(false);
				return await entered.Task.WaitAsync(__startTimeout).ConfigureAwait(false);
			}
			catch (TimeoutException) {
				bool inSession = _machine.State == WorkflowState.RemoteService && _coordinator.IsActive(lease);
				_logger?.LogError($"{nameof(WorkflowRemoteServiceHost)}: sesija {session.SessionId} nije potvrdila ulazak u " +
								  $"{WorkflowState.RemoteService} za {__startTimeout.TotalSeconds:0} s (stanje {_machine.State}).");
				if (!inSession) {
					_coordinator.ReleaseIfReserved(lease);
				}
				return inSession;
			}
			finally {
				lock (_lock) {
					if (_pending?.Entered == entered) {
						_pending = null;
					}
				}
			}
		}

		public void End(KioskLease lease)
			=> _ = _machine.FireGuardedAsync(() => _coordinator.IsActive(lease), WorkflowTrigger.RemoteServiceEnded);

		public IReadOnlyList<int> GetUnavailableModules() => _unavailableModules();

		public DoorStatesSnapshot? GetDoorStates() => _doorStates?.Invoke();

		public void InvalidateDoorState(int doorNumber) => _invalidateDoorStatus?.Invoke(doorNumber);

		public Task PauseDoorWatcherAsync() => _pauseDoorWatcher();
	}
}
