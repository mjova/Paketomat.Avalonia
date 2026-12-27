using Microsoft.Extensions.Logging;
using TopPos.Agent.Contracts;

namespace TopPos.Kiosk.AgentCommunication
{
	/// <summary>Da li serviser sme da unese servisni ključ; <paramref name="CooldownUntilUtc"/> je aktivna pauza (dugme onemogućeno).</summary>
	public sealed record ServiceUnlockAvailability(bool Available, DateTimeOffset? CooldownUntilUtc)
	{
		public static readonly ServiceUnlockAvailability None = new(false, null);
	}

	/// <summary>
	/// Ishod pokušaja za ekran: <see cref="ServiceUnlockResults"/> od Agenta ili lokalni (<see cref="NoAgent"/>,
	/// <see cref="Timeout"/>, <see cref="Closed"/>). Uz <see cref="ServiceUnlockResults.Ok"/> vlasnik ekrana ili počinje sesiju
	/// (<see cref="TryBeginStart"/>, pa <see cref="CompleteStart"/>) ili je odbija (<see cref="Decline"/>); ishod je odgovor Agentu
	/// na <see cref="AgentCommands.ServiceUnlockResult"/>. Početak i odustajanje (i istek čekanja na strani koordinatora) se
	/// isključuju: pobeđuje prvi.
	/// </summary>
	public sealed class ServiceUnlockOutcome
	{
		/// <summary>Nema pretplaćenog Agenta koji može da proverava, ili pokušaj nije mogao da se pošalje.</summary>
		public const string NoAgent = "NoAgent";
		/// <summary>Agent nije odgovorio u roku (<see cref="ServiceUnlockLimits.ResultTimeoutSeconds"/>).</summary>
		public const string Timeout = "Timeout";
		/// <summary>Unos je zatvoren pre ishoda.</summary>
		public const string Closed = "Closed";

		/// <summary>Poruka Agentu i u dnevniku kad sesija nije počela u roku (istek iz tajmera ili iz guard-a, ista).</summary>
		public const string StartTimeoutMessage = "Rok za početak je istekao; servisna sesija nije počela.";

		private readonly TaskCompletionSource<AgentCommandResult>? _start;
		private readonly TimeProvider? _timeProvider;
		private readonly long _okReceivedAt;
		private readonly TimeSpan _startTimeout;
		private int _startState;    // 0 čeka, 1 počinje, 2 odbijen ili istekao

		internal ServiceUnlockOutcome(string result, string? attemptId = null, DateTimeOffset? cooldownUntilUtc = null,
									  IReadOnlyList<LayoutBox>? layout = null, TaskCompletionSource<AgentCommandResult>? start = null,
									  TimeProvider? timeProvider = null, TimeSpan? startTimeout = null)
		{
			Result = result;
			AttemptId = attemptId;
			CooldownUntilUtc = cooldownUntilUtc;
			Layout = layout;
			_start = start;
			_timeProvider = timeProvider;
			_okReceivedAt = timeProvider?.GetTimestamp() ?? 0;
			_startTimeout = startTimeout ?? System.Threading.Timeout.InfiniteTimeSpan;
		}

		/// <summary>Neuspeh koji Agent dobija kad sesija nije počela u roku.</summary>
		internal static AgentCommandResult StartTimedOut() => new(AgentResultCodes.InternalError, StartTimeoutMessage);

		public string Result { get; }

		public string? AttemptId { get; }

		public DateTimeOffset? CooldownUntilUtc { get; }

		/// <summary>Raspored iz <see cref="ServiceUnlockResultPayload.Layout"/> (samo uz <see cref="ServiceUnlockResults.Ok"/>).</summary>
		public IReadOnlyList<LayoutBox>? Layout { get; }

		public bool IsOk => Result == ServiceUnlockResults.Ok;

		/// <summary>Ok je odbijen ili je Agentu istekao rok: sesija se ne pokreće (provera bez dejstva, pre posla oko početka).</summary>
		public bool IsStartDeclined => Volatile.Read(ref _startState) == 2;

		/// <summary>
		/// Tačka bez povratka, u trenutku ulaska sesije u workflow (guard prelaza): false kad je Ok već odbijen ili je Agentu
		/// istekao rok (sesija se tada ne pokreće). Posle true <see cref="Decline"/> više nema dejstva. Rok se proverava i ovde:
		/// guard koji stigne posle roka, a pre nego što tajmer odbije početak, sam ga odbija.
		/// </summary>
		public bool TryBeginStart()
		{
			if (_start == null) {
				return false;
			}
			if (_timeProvider != null && _startTimeout != System.Threading.Timeout.InfiniteTimeSpan && _timeProvider.GetElapsedTime(_okReceivedAt) >= _startTimeout) {
				Decline(StartTimedOut());
				return false;
			}
			return Interlocked.CompareExchange(ref _startState, 1, 0) == 0;
		}

		/// <summary>Ishod početka sesije posle <see cref="TryBeginStart"/>; drugi poziv nema dejstva.</summary>
		public void CompleteStart(AgentCommandResult result) => _start?.TrySetResult(result);

		/// <summary>Ok se ne izvršava (unos zatvoren, istek): Agent dobija <paramref name="result"/>, ako sesija već nije počela.</summary>
		public bool Decline(AgentCommandResult result)
		{
			if (_start == null || Interlocked.CompareExchange(ref _startState, 2, 0) != 0) {
				return false;
			}
			_start.TrySetResult(result);
			return true;
		}

		internal Task<AgentCommandResult> StartTask => _start!.Task;
	}

	/// <summary>
	/// Servisni ključ na strani kioska (ugovor ServiceUnlock.md, 25.12.2026): stanje Agenta po vezi
	/// (<see cref="AgentCommands.ServiceUnlockState"/>), jedan otvoren pokušaj (<see cref="AgentEvents.ServiceUnlockAttempt"/>) i
	/// njegov ishod (<see cref="AgentCommands.ServiceUnlockResult"/>). Ključ ne zna i ne proverava. Stanje važi dok traje
	/// pretplata veze koja ga je javila; prekid veze ili nova pretplata ga brišu.
	/// </summary>
	public sealed class ServiceUnlockCoordinator : IDisposable
	{

		private readonly Lock _lock = new();
		private readonly Dictionary<int, ConnectionState> _connections = [];
		private readonly TimeProvider _timeProvider;
		private readonly ILogger? _logger;
		private readonly TimeSpan _resultTimeout;
		// Koliko Agent najviše čeka odgovor na Ok dok sesija počinje (provere uređaja, rezervacija, dnevnik, workflow).
		private readonly TimeSpan _startTimeout;
		private long _order;
		private Attempt? _attempt;
		private ITimer? _cooldownTimer;
		private bool _disposed;

		/// <param name="resultTimeout">Rok za ishod (testovi); podrazumevano <see cref="ServiceUnlockLimits.ResultTimeoutSeconds"/>.</param>
		/// <param name="startTimeout">Rok za početak sesije posle Ok (testovi); podrazumevano 30 s.</param>
		public ServiceUnlockCoordinator(ILogger? logger, TimeProvider? timeProvider = null, TimeSpan? resultTimeout = null, TimeSpan? startTimeout = null)
		{
			// Agent šalje Ok sa TTL 30 s (AgentProtocol.MaxRequestTtlSeconds) i čeka 40 s: konačan odgovor mora stići pre TTL-a.
			_startTimeout = startTimeout ?? TimeSpan.FromSeconds(25);
			_logger = logger;
			_timeProvider = timeProvider ?? TimeProvider.System;
			_resultTimeout = resultTimeout ?? TimeSpan.FromSeconds(ServiceUnlockLimits.ResultTimeoutSeconds);
		}

		public TimeProvider TimeProvider => _timeProvider;

		/// <summary>Promena dostupnosti (stanje Agenta, prekid veze, kraj pauze). Poziva se van lock-a, sa bilo koje niti.</summary>
		public event Action? AvailabilityChanged;

		public ServiceUnlockAvailability Availability {
			get {
				lock (_lock) {
					return Compute(_timeProvider.GetUtcNow(), out _);
				}
			}
		}

		/// <summary>Pokušaj čeka ishod.</summary>
		public bool IsAttemptOpen {
			get { lock (_lock) { return _attempt != null; } }
		}

		// ─── Komande Agenta (nit veze) ─────────────────────────────────────────

		/// <summary>
		/// <see cref="AgentCommands.ServiceUnlockState"/> sa pretplaćene veze. <paramref name="send"/> šalje pokušaj na tu vezu
		/// (false = nije stavljen u red). Otvoren pokušaj na toj vezi se zatvara kad provera više nije moguća.
		/// </summary>
		public AgentCommandResult HandleState(int connectionId, ServiceUnlockStatePayload payload, Func<ServiceUnlockAttemptPayload, bool> send)
		{
			ServiceUnlockOutcome? closed = null;
			Attempt? attempt = null;
			lock (_lock) {
				var now = _timeProvider.GetUtcNow();
				_connections[connectionId] = new ConnectionState(send, payload.Available, payload.CooldownUntilUtc, ++_order);
				if (_attempt is { } open && open.ConnectionId == connectionId && (!payload.Available || payload.CooldownUntilUtc > now)) {
					attempt = open;
					_attempt = null;
					closed = payload.CooldownUntilUtc > now
						? new ServiceUnlockOutcome(ServiceUnlockResults.Cooldown, open.Id, payload.CooldownUntilUtc)
						: new ServiceUnlockOutcome(ServiceUnlockResults.Unavailable, open.Id);
				}
				ScheduleCooldownEnd(now);
			}
			_logger?.LogInformation("Servisni ključ: Agent (veza {ConnectionId}) javlja Available={Available}, pauza do {Cooldown}.",
									connectionId, payload.Available, payload.CooldownUntilUtc?.ToString("O") ?? "-");
			if (closed != null && attempt != null) {
				_logger?.LogInformation("Servisni ključ: pokušaj {AttemptId} zatvoren stanjem Agenta ({Result}).", attempt.Id, closed.Result);
				attempt.Outcome.TrySetResult(closed);
			}
			RaiseAvailabilityChanged();
			return new(AgentResultCodes.Completed, null);
		}

		/// <summary>
		/// <see cref="AgentCommands.ServiceUnlockResult"/>: prihvata se jednom, samo sa veze koja je primila pokušaj i pre roka.
		/// Uz <see cref="ServiceUnlockResults.Ok"/> odgovor čeka ishod početka sesije (<see cref="ServiceUnlockOutcome.CompleteStart"/>).
		/// </summary>
		public AgentCommandResult HandleResult(int connectionId, ServiceUnlockResultPayload payload)
		{
			Attempt attempt;
			ServiceUnlockOutcome outcome;
			TaskCompletionSource<AgentCommandResult>? start = null;
			lock (_lock) {
				var now = _timeProvider.GetUtcNow();
				if (_attempt is not { } open || open.Id != payload.AttemptId) {
					return new(AgentResultCodes.InvalidRequest, "Pokušaj nije otvoren (nepoznat, zatvoren ili istekao); bez dejstva.");
				}
				if (open.ConnectionId != connectionId) {
					return new(AgentResultCodes.InvalidRequest, "Pokušaj je poslat na drugu vezu; bez dejstva.");
				}
				if (now > open.Deadline) {
					// Rok je prošao, a čekanje ekrana se još nije probudilo: pokušaj se zatvara ovde, kao istek.
					_attempt = null;
					open.Outcome.TrySetResult(new ServiceUnlockOutcome(ServiceUnlockOutcome.Timeout, open.Id));
					return new(AgentResultCodes.InvalidRequest, "Rok pokušaja je istekao; bez dejstva.");
				}
				_attempt = null;
				attempt = open;
				if (payload.CooldownUntilUtc > now && _connections.TryGetValue(connectionId, out var state)) {
					// Pauza važi odmah, i pre nego što Agent pošalje novo stanje.
					_connections[connectionId] = state with { CooldownUntilUtc = payload.CooldownUntilUtc };
					ScheduleCooldownEnd(now);
				}
				if (payload.Result == ServiceUnlockResults.Ok) {
					start = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
				}
				outcome = new ServiceUnlockOutcome(payload.Result, open.Id, payload.CooldownUntilUtc,
												   payload.Result == ServiceUnlockResults.Ok ? payload.Layout : null, start, _timeProvider, _startTimeout);
			}
			_logger?.LogInformation("Servisni ključ: pokušaj {AttemptId} → {Result} (pauza do {Cooldown}, raspored {Layout}).",
									attempt.Id, payload.Result, payload.CooldownUntilUtc?.ToString("O") ?? "-",
									outcome.Layout is { } layout ? $"{layout.Count} poz." : "-");
			attempt.Outcome.TrySetResult(outcome);
			if (payload.CooldownUntilUtc != null) {
				RaiseAvailabilityChanged();
			}
			return start == null
				? new(AgentResultCodes.Completed, "Ishod je primljen.")
				: AgentCommandResult.Deferred(WaitForStartAsync(outcome));
		}

		// Rok važi do početka sesije: posle isteka sesija više ne sme da počne (Agent je dobio neuspeh), a sesija koja je počela
		// pre isteka dobija svoj ishod.
		private async Task<AgentCommandResult> WaitForStartAsync(ServiceUnlockOutcome outcome)
		{
			try {
				return await outcome.StartTask.WaitAsync(_startTimeout, _timeProvider).ConfigureAwait(false);
			}
			catch (TimeoutException) {
				if (outcome.Decline(ServiceUnlockOutcome.StartTimedOut())) {
					_logger?.LogWarning("Servisni ključ: servisna sesija (pokušaj {AttemptId}) nije počela u roku od {Timeout}; neće ni početi.",
										outcome.AttemptId, _startTimeout);
				}
				return await outcome.StartTask.ConfigureAwait(false);
			}
		}

		/// <summary>Pokušaj još čeka ishod (pisac veze ne šalje Agentu zatvoren pokušaj).</summary>
		public bool IsOpen(string attemptId)
		{
			lock (_lock) {
				return _attempt?.Id == attemptId;
			}
		}

		/// <summary>Veza je zatvorena: njeno stanje se briše, a otvoren pokušaj na njoj se zatvara.</summary>
		public void ConnectionClosed(int connectionId) => Forget(connectionId, "veza je zatvorena");

		/// <summary>Nova pretplata na vezi: stanje važi tek kad ga Agent ponovo javi.</summary>
		public void SubscriptionStarted(int connectionId) => Forget(connectionId, "nova pretplata");

		private void Forget(int connectionId, string reason)
		{
			Attempt? closed = null;
			bool removed;
			lock (_lock) {
				removed = _connections.Remove(connectionId);
				if (_attempt?.ConnectionId == connectionId) {
					closed = _attempt;
					_attempt = null;
				}
				ScheduleCooldownEnd(_timeProvider.GetUtcNow());
			}
			if (closed != null) {
				_logger?.LogInformation("Servisni ključ: pokušaj {AttemptId} zatvoren ({Reason}).", closed.Id, reason);
				closed.Outcome.TrySetResult(new ServiceUnlockOutcome(ServiceUnlockOutcome.NoAgent, closed.Id));
			}
			if (removed) {
				RaiseAvailabilityChanged();
			}
		}

		// ─── Ekran ─────────────────────────────────────────────────────────────

		/// <summary>
		/// Šalje uneti ključ Agentu i čeka ishod najviše <see cref="ServiceUnlockLimits.ResultTimeoutSeconds"/>. Otkazivanje
		/// (<paramref name="cancellationToken"/>, unos zatvoren) zatvara pokušaj; ishod <see cref="ServiceUnlockResults.Ok"/> koji
		/// je stigao pre toga se odbija Agentu (<see cref="AgentResultCodes.NotReady"/>), a ekran dobija <see cref="ServiceUnlockOutcome.Closed"/>.
		/// </summary>
		public async Task<ServiceUnlockOutcome> SubmitAsync(string code, CancellationToken cancellationToken = default)
		{
			Attempt attempt;
			Func<ServiceUnlockAttemptPayload, bool> send;
			lock (_lock) {
				var now = _timeProvider.GetUtcNow();
				var availability = Compute(now, out var target);
				if (_attempt != null || !availability.Available || target is not { } connectionId) {
					return availability.CooldownUntilUtc is { } until
						? new ServiceUnlockOutcome(ServiceUnlockResults.Cooldown, cooldownUntilUtc: until)
						: new ServiceUnlockOutcome(NoAgentOrBusy());
				}
				send = _connections[connectionId].Send;
				attempt = new Attempt(Guid.NewGuid().ToString(), connectionId, now + _resultTimeout,
									  new TaskCompletionSource<ServiceUnlockOutcome>(TaskCreationOptions.RunContinuationsAsynchronously));
				_attempt = attempt;
			}
			var payload = new ServiceUnlockAttemptPayload { AttemptId = attempt.Id, Code = code, EnteredAtUtc = _timeProvider.GetUtcNow() };
			_logger?.LogInformation("Servisni ključ: pokušaj {AttemptId}, ključ „{Code}“, šalje se Agentu (veza {ConnectionId}).",
									attempt.Id, code, attempt.ConnectionId);
			if (!send(payload)) {
				_logger?.LogWarning("Servisni ključ: pokušaj {AttemptId} nije poslat (veza se zatvara).", attempt.Id);
				Close(attempt, new ServiceUnlockOutcome(ServiceUnlockOutcome.NoAgent, attempt.Id));
				return await attempt.Outcome.Task.ConfigureAwait(false);
			}
			try {
				return await attempt.Outcome.Task.WaitAsync(_resultTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
			}
			catch (TimeoutException) {
				if (Close(attempt, new ServiceUnlockOutcome(ServiceUnlockOutcome.Timeout, attempt.Id))) {
					_logger?.LogWarning("Servisni ključ: Agent nije odgovorio na pokušaj {AttemptId} u roku od {Timeout}.", attempt.Id, _resultTimeout);
				}
				return await attempt.Outcome.Task.ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				if (Close(attempt, new ServiceUnlockOutcome(ServiceUnlockOutcome.Closed, attempt.Id))) {
					_logger?.LogInformation("Servisni ključ: unos zatvoren, pokušaj {AttemptId} je zatvoren bez ishoda.", attempt.Id);
					return await attempt.Outcome.Task.ConfigureAwait(false);
				}
				// Ishod je stigao pre zatvaranja: Ok se ne izvršava.
				var outcome = await attempt.Outcome.Task.ConfigureAwait(false);
				outcome.Decline(new(AgentResultCodes.NotReady, "Unos ključa je zatvoren; servisna sesija nije počela."));
				return new ServiceUnlockOutcome(ServiceUnlockOutcome.Closed, attempt.Id);
			}

			string NoAgentOrBusy() => _attempt != null ? ServiceUnlockOutcome.Closed : ServiceUnlockOutcome.NoAgent;
		}

		// Zatvara pokušaj ako je još otvoren; false = ishod je već stigao (ili ga je zatvorilo nešto drugo).
		private bool Close(Attempt attempt, ServiceUnlockOutcome outcome)
		{
			lock (_lock) {
				if (_attempt != attempt) {
					return false;
				}
				_attempt = null;
			}
			attempt.Outcome.TrySetResult(outcome);
			return true;
		}

		// Odlučuje poslednje javljeno stanje među živim vezama; pokušaj ide na tu vezu.
		private ServiceUnlockAvailability Compute(DateTimeOffset now, out int? target)
		{
			target = null;
			KeyValuePair<int, ConnectionState>? latest = null;
			foreach (var entry in _connections) {
				if (latest == null || entry.Value.Order > latest.Value.Value.Order) {
					latest = entry;
				}
			}
			if (latest is not { } last) {
				return ServiceUnlockAvailability.None;
			}
			var cooldown = last.Value.CooldownUntilUtc > now ? last.Value.CooldownUntilUtc : null;
			if (!last.Value.Available || cooldown != null) {
				return new(false, cooldown);
			}
			target = last.Key;
			return new(true, null);
		}

		// Najduže čekanje jednog otkucaja; daleka pauza se zakazuje u koracima (tajmer ne prima proizvoljno dug rok).
		private static readonly TimeSpan __maxCooldownTick = TimeSpan.FromHours(1);

		// Kraj najskorije pauze javlja promenu dostupnosti (dugme se samo omogućava); svaki otkucaj zakazuje sledeći kraj
		// (više veza, daleka pauza). Pod lock-om.
		private void ScheduleCooldownEnd(DateTimeOffset now)
		{
			if (_disposed) {
				return;
			}
			_cooldownTimer?.Dispose();
			_cooldownTimer = null;
			if (_connections.Values.Select(c => c.CooldownUntilUtc).Where(c => c > now).Min() is not { } until) {
				return;
			}
			var due = until - now + TimeSpan.FromMilliseconds(50);
			_cooldownTimer = _timeProvider.CreateTimer(_ => OnCooldownTick(), null, due < __maxCooldownTick ? due : __maxCooldownTick, Timeout.InfiniteTimeSpan);
		}

		private void OnCooldownTick()
		{
			lock (_lock) {
				ScheduleCooldownEnd(_timeProvider.GetUtcNow());
			}
			RaiseAvailabilityChanged();
		}

		private void RaiseAvailabilityChanged()
		{
			try {
				AvailabilityChanged?.Invoke();
			}
			catch (Exception ex) {
				_logger?.LogError(ex, "Servisni ključ: obrada promene dostupnosti bacila je izuzetak.");
			}
		}

		public void Dispose()
		{
			lock (_lock) {
				_disposed = true;
				_cooldownTimer?.Dispose();
				_cooldownTimer = null;
			}
		}

		private sealed record ConnectionState(Func<ServiceUnlockAttemptPayload, bool> Send, bool Available, DateTimeOffset? CooldownUntilUtc, long Order);

		private sealed record Attempt(string Id, int ConnectionId, DateTimeOffset Deadline, TaskCompletionSource<ServiceUnlockOutcome> Outcome);
	}
}