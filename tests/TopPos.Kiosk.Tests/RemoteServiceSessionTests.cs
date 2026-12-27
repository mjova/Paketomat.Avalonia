using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.AgentCommunication;
using TopPos.Kiosk.Workflow;
using TopPos.LockController;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>
	/// <see cref="RemoteServiceSession"/>: prijava servisera, otvaranje bez ponavljanja, ishodi po vratima, kraj i dnevnik.
	/// Kontroler je lažan, vreme ručno, a razmak magistrale se beleži umesto da se čeka.
	/// </summary>
	public class RemoteServiceSessionTests : IDisposable
	{
		private const string __code = "123456";
		private const string __sessionId = "s1";

		private sealed class ManualTime(DateTimeOffset now) : TimeProvider
		{
			public DateTimeOffset Now { get; set; } = now;

			public override DateTimeOffset GetUtcNow() => Now;
		}

		/// <summary>Lažni kontroler: ishod po vratima, stanje po modulu na kraju i opciona barijera pre otvaranja.</summary>
		internal class FakeController(int doorsPerModule) : ILockControllerClient
		{
			public ConcurrentQueue<int> Opened { get; } = new();
			public ConcurrentQueue<int> CheckedModules { get; } = new();
			public Dictionary<int, DoorOpenAttempt> Attempts { get; } = [];
			public HashSet<int> SilentModules { get; } = [];
			public HashSet<int> OpenDoorsAtEnd { get; } = [];
			public Func<int, Task>? BeforeOpen { get; set; }

			public int NumberOfDoorsPerController => doorsPerModule;

			public async ValueTask<DoorOpenAttempt> OpenDoorOnce(int doorNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken)
			{
				if (BeforeOpen != null) {
					await BeforeOpen(doorNumber);
				}
				Opened.Enqueue(doorNumber);
				return Attempts.TryGetValue(doorNumber, out var attempt) ? attempt : new DoorOpenAttempt(true, DoorStatusCode.Open);
			}

			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken)
			{
				CheckedModules.Enqueue(moduleNumber);
				// Praćenje vrata čita sa druge niti dok test menja stanje (SetOpen, SetSilent).
				lock (OpenDoorsAtEnd) {
					if (SilentModules.Contains(moduleNumber)) {
						return ValueTask.FromResult<DoorStatusCode[]?>(null);
					}
					var first = (moduleNumber - 1) * doorsPerModule + 1;
					var statuses = Enumerable.Range(first, doorsPerModule)
											 .Select(d => OpenDoorsAtEnd.Contains(d) ? DoorStatusCode.Open : DoorStatusCode.Closed)
											 .ToArray();
					return ValueTask.FromResult<DoorStatusCode[]?>(statuses);
				}
			}

			public void SetOpen(int door, bool open)
			{
				lock (OpenDoorsAtEnd) {
					if (open) {
						OpenDoorsAtEnd.Add(door);
					}
					else {
						OpenDoorsAtEnd.Remove(door);
					}
				}
			}

			public void SetSilent(int module, bool silent)
			{
				lock (OpenDoorsAtEnd) {
					if (silent) {
						SilentModules.Add(module);
					}
					else {
						SilentModules.Remove(module);
					}
				}
			}

			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, CancellationToken cancellationToken)
				=> CheckDoorMultiple(moduleNumber, null, cancellationToken);
			public ValueTask<DoorStatusCode[]?> CheckDoorMultiple(int moduleNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken)
				=> CheckDoorMultiple(moduleNumber, receiveTimeout, cancellationToken);
			public ValueTask<DoorStatusCode?> OpenDoorSingle(int doorNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> OpenDoorSingle(int doorNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> OpenDoorSingle(int doorNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
			public ValueTask<DoorStatusCode?> CheckDoorSingle(int doorNumber, TimeSpan? sendTimeout, TimeSpan? receiveTimeout, CancellationToken cancellationToken) => throw new NotSupportedException();
		}

		// Produkcijska mapa: test oporavka proverava i registraciju obe početne komande.
		private static readonly IReadOnlyDictionary<string, Func<AgentOperationRecord, AgentOperationRecord>> __recoverers = RemoteServiceManager.Recoverers;

		private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("toppos-remote-service-");
		private readonly ManualTime _time = new(new DateTimeOffset(2026, 10, 25, 10, 0, 0, TimeSpan.Zero));
		private readonly KioskStatusSource _status;
		private readonly ConcurrentQueue<TimeSpan> _delays = new();
		private int _endedCalls;
		private readonly List<RemoteServiceSession> _scanning = [];

		public RemoteServiceSessionTests()
		{
			_status = new KioskStatusSource("L1", logger: null, _time);
		}

		public void Dispose()
		{
			// Praćenje vrata upisuje u dnevnik sa druge niti: kraj sesije čeka i njegov upis, pa tek onda folder sme da se obriše.
			foreach (var session in _scanning) {
				session.EndFromPortalAsync().GetAwaiter().GetResult();
				session.Dispose();
			}
			_dir.Delete(recursive: true);
		}

		private string Folder => Path.Combine(_dir.FullName, "AgentOperations");

		private AgentOperationJournal OpenJournal(string? folder = null)
		{
			var journal = new AgentOperationJournal(folder ?? Folder, logger: null, _time);
			journal.Initialize(__recoverers);
			return journal;
		}

		private RemoteServiceSession Create(FakeController controller, AgentOperationJournal? journal = null, int lockerBoxCount = 16,
											TimeSpan? commandGap = null, Func<Task>? pauseDoorWatcher = null,
											string kind = RemoteServiceKinds.RemoteService, DoorStatesSnapshot? baseline = null,
											TimeSpan? scanInterval = null, IReadOnlyList<int>? unavailableModules = null,
											Func<TimeSpan, Task>? delay = null, Action<int>? invalidateDoorWatcher = null)
		{
			var session = new RemoteServiceSession(new RemoteServiceSessionOptions {
						SessionId = __sessionId,
						Kind = kind,
						PresenceCode = __code,
						IdleTimeout = TimeSpan.FromSeconds(600),
						LockerBoxCount = lockerBoxCount,
						CommandGap = commandGap ?? TimeSpan.Zero,
						UnavailableModulesAtStart = unavailableModules ?? [],
						DoorStatesBaseline = baseline,
						DoorScanInterval = scanInterval,
						SaveRetryDelays = [TimeSpan.FromMilliseconds(20)],
						EndSaveRetryDelays = [TimeSpan.FromMilliseconds(20)],
					},
					controller, journal ?? OpenJournal(), _status, logger: null, _time,
					pauseDoorWatcher,
					delay: delay ?? (d => { _delays.Enqueue(d); return Task.CompletedTask; }),
					onEnded: _ => Interlocked.Increment(ref _endedCalls),
					invalidateDoorWatcher: invalidateDoorWatcher);
			if (scanInterval != null) {
				_scanning.Add(session);
			}
			return session;
		}

		private async Task<RemoteServiceSession> Active(FakeController controller, AgentOperationJournal? journal = null, int lockerBoxCount = 16,
														TimeSpan? commandGap = null, string kind = RemoteServiceKinds.RemoteService,
														DoorStatesSnapshot? baseline = null, TimeSpan? scanInterval = null,
														IReadOnlyList<int>? unavailableModules = null, Func<TimeSpan, Task>? delay = null)
		{
			var session = Create(controller, journal, lockerBoxCount, commandGap, kind: kind, baseline: baseline, scanInterval: scanInterval,
								 unavailableModules: unavailableModules, delay: delay);
			Assert.True(await session.StartAsync());
			await session.MarkWorkflowEnteredAsync();
			session.StartDoorScan();
			Assert.Equal(PresenceCodeResult.Accepted, await session.SubmitPresenceCodeAsync(__code));
			return session;
		}

		private static async Task<OpenDoorsStart> OpenAndWait(RemoteServiceSession session, IReadOnlyList<int>? doors, bool all = false,
															  string? requestId = null)
		{
			var start = await session.StartOpenDoorsAsync(doors, all, DoorOpenSources.Portal, requestId);
			Assert.Equal(AgentResultCodes.InProgress, start.ResultCode);
			await start.Completion!;
			return start;
		}

		private static async Task WaitUntilAsync(Func<bool> condition)
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
			while (!condition()) {
				Assert.True(DateTime.UtcNow < deadline, "uslov nije ispunjen u roku");
				await Task.Delay(10);
			}
		}

		private static Dictionary<int, string> Outcomes(RemoteServiceResult result)
			=> result.Openings.ToDictionary(o => o.DoorNumber, o => o.Outcome);

		private RemoteServiceResult ReadSessionFile()
		{
			var file = Path.Combine(Folder, AgentOperationJournal.FileNameOf(__sessionId));
			var record = JsonSerializer.Deserialize<AgentOperationRecord>(File.ReadAllBytes(file), AgentJson.Options)!;
			return record.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!;
		}

		// --- prijava ---

		[Fact]
		public async Task Start_sets_operation_in_status_and_writes_session_record()
		{
			var journal = OpenJournal();
			var session = Create(new FakeController(8), journal);

			Assert.True(await session.StartAsync());
			await session.MarkWorkflowEnteredAsync();

			Assert.Equal(__sessionId, _status.Current.ActiveOperationId);
			Assert.Equal(RemoteServiceKinds.RemoteService, _status.Current.Activity);
			Assert.True(journal.TryGet(__sessionId, out var record));
			Assert.Equal(AgentCommands.BeginRemoteService, record.Command);
			Assert.Equal(AgentResultCodes.InProgress, record.ResultCode);
			Assert.Equal(RemoteServicePhases.AwaitingTechnician, ReadSessionFile().Phase);
			Assert.DoesNotContain(__code, File.ReadAllText(Path.Combine(Folder, AgentOperationJournal.FileNameOf(__sessionId))));
		}

		[Fact]
		public async Task Correct_code_activates_session_and_raises_sequence()
		{
			var session = Create(new FakeController(8));
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			Assert.Equal(PresenceCodeResult.Accepted, await session.SubmitPresenceCodeAsync(" 123456 "));

			var result = session.GetResult();
			Assert.Equal(RemoteServicePhases.Active, result.Phase);
			Assert.Equal(_time.Now, result.AuthenticatedAtUtc);
			Assert.Equal(1, result.LastSequence);
			Assert.Equal(1, _status.Current.OperationSequence);
			Assert.Equal(_time.Now.AddSeconds(600), session.IdleDeadline);
		}

		[Fact]
		public async Task Third_wrong_code_ends_session_as_AuthFailed_without_controller_calls()
		{
			var controller = new FakeController(8);
			var journal = OpenJournal();
			var session = Create(controller, journal);
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			Assert.Equal(PresenceCodeResult.Rejected, await session.SubmitPresenceCodeAsync("1"));
			Assert.Equal(2, session.RemainingAuthAttempts);
			Assert.Equal(PresenceCodeResult.Rejected, await session.SubmitPresenceCodeAsync("2"));
			Assert.Equal(PresenceCodeResult.Failed, await session.SubmitPresenceCodeAsync("3"));
			Assert.Equal(PresenceCodeResult.NotAwaiting, await session.SubmitPresenceCodeAsync(__code));

			var result = session.GetResult();
			Assert.Equal(RemoteServicePhases.Ended, result.Phase);
			Assert.Equal(RemoteServiceEndModes.AuthFailed, result.EndMode);
			Assert.Equal(3, result.FailedAuthAttempts);
			Assert.Equal(4, result.LastSequence);    // tri pokušaja i kraj
			Assert.Empty(result.DoorsNotClosed!);
			Assert.Empty(controller.CheckedModules);
			Assert.Equal(1, _endedCalls);
			Assert.Null(_status.Current.ActiveOperationId);
			Assert.True(journal.TryGet(__sessionId, out var record));
			Assert.Equal(AgentResultCodes.Completed, record.ResultCode);
		}

		// v4: upis se zadržava zaključanim fajlom sesije (FileShare.None); na Linuxu zaključavanje ne zaustavlja zamenu fajla
		// (upis ide preko privremenog fajla), pa razmak koji test proverava ne nastaje.
		[WindowsFact("zaključan fajl zadržava upis samo na Windows-u")]
		public async Task Correct_code_while_third_wrong_code_is_being_saved_is_not_accepted()
		{
			var controller = new FakeController(8);
			var session = Create(controller);
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();
			await session.SubmitPresenceCodeAsync("1");
			await session.SubmitPresenceCodeAsync("2");

			// Zaključan fajl sesije drži upis trećeg pokušaja (zamena se ponavlja), pa kraj AuthFailed još nije počeo.
			Task<PresenceCodeResult> third, correct;
			using (new FileStream(Path.Combine(Folder, AgentOperationJournal.FileNameOf(__sessionId)), FileMode.Open, FileAccess.Read, FileShare.None)) {
				third = session.SubmitPresenceCodeAsync("3");
				await WaitUntilAsync(() => session.RemainingAuthAttempts == 0);
				correct = session.SubmitPresenceCodeAsync(__code);
				Assert.Equal(AgentResultCodes.TechnicianNotPresent, (await session.StartOpenDoorsAsync([1], false, DoorOpenSources.Portal)).ResultCode);
			}

			Assert.Equal(PresenceCodeResult.Failed, await third);
			Assert.Equal(PresenceCodeResult.NotAwaiting, await correct);
			var result = session.GetResult();
			Assert.Equal(RemoteServiceEndModes.AuthFailed, result.EndMode);
			Assert.Null(result.AuthenticatedAtUtc);
			Assert.Empty(controller.Opened);
		}

		[Fact]
		public async Task No_login_within_auth_timeout_ends_session_as_AuthTimeout()
		{
			var session = Create(new FakeController(8));
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			_time.Now += TimeSpan.FromSeconds(RemoteServiceLimits.AuthTimeoutSeconds - 1);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServicePhases.AwaitingTechnician, session.Phase);

			_time.Now += TimeSpan.FromSeconds(1);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServiceEndModes.AuthTimeout, session.GetResult().EndMode);
			Assert.Equal(1, _endedCalls);
		}

		[Fact]
		public async Task Correct_code_after_auth_timeout_is_not_accepted()
		{
			var session = Create(new FakeController(8));
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();
			_time.Now += TimeSpan.FromSeconds(RemoteServiceLimits.AuthTimeoutSeconds);

			Assert.Equal(PresenceCodeResult.NotAwaiting, await session.SubmitPresenceCodeAsync(__code));
			Assert.Equal(RemoteServiceEndModes.AuthTimeout, session.GetResult().EndMode);
		}

		[Fact]
		public async Task OpenDoors_before_login_is_TechnicianNotPresent()
		{
			var controller = new FakeController(8);
			var session = Create(controller);
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			var start = await session.StartOpenDoorsAsync([1], all: false, DoorOpenSources.Portal, "r1");

			Assert.Equal(AgentResultCodes.TechnicianNotPresent, start.ResultCode);
			Assert.Empty(controller.Opened);
		}

		[Fact]
		public async Task Portal_end_before_login_is_PortalCancelled_without_reading_doors()
		{
			var controller = new FakeController(8);
			var session = Create(controller);
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			var (code, result) = await session.EndFromPortalAsync();

			Assert.Equal(AgentResultCodes.Completed, code);
			Assert.Equal(RemoteServiceEndModes.PortalCancelled, result!.EndMode);
			Assert.Empty(controller.CheckedModules);
		}

		// --- otvaranje ---

		[Fact]
		public async Task Outcomes_map_from_controller_attempt_and_silent_module_is_skipped()
		{
			var controller = new FakeController(8);
			controller.Attempts[2] = new DoorOpenAttempt(true, DoorStatusCode.Closed);
			controller.Attempts[9] = new DoorOpenAttempt(true, null);      // modul 2 ne odgovara
			var session = await Active(controller);

			await OpenAndWait(session, [1, 2, 9, 10, 11, 3]);

			var result = session.GetResult();
			var outcomes = Outcomes(result);
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, outcomes[1]);
			Assert.Equal(DoorOpenOutcomes.OpenNotConfirmed, outcomes[2]);
			Assert.Equal(DoorOpenOutcomes.OutcomeUnknown, outcomes[9]);
			Assert.Equal(DoorOpenOutcomes.ModuleUnavailable, outcomes[10]);
			Assert.Equal(DoorOpenOutcomes.ModuleUnavailable, outcomes[11]);
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, outcomes[3]);
			Assert.Equal([1, 2, 9, 3], controller.Opened);                  // 10 i 11 se ne šalju
			Assert.Equal([2], result.ModuleErrors.Select(e => e.ModuleNumber));
			Assert.Equal([2], session.FailedModules);
			Assert.Equal([1, 3, 9], session.DoorsPossiblyOpen());
		}

		[Fact]
		public async Task Opening_that_was_not_sent_keeps_door_possibly_open_also_after_restart()
		{
			var controller = new FakeController(8);
			var session = await Active(controller);
			await OpenAndWait(session, [3, 10]);                            // oba otvorena

			controller.Attempts[3] = new DoorOpenAttempt(true, DoorStatusCode.Closed);
			controller.Attempts[9] = DoorOpenAttempt.NotSent;               // modul 2 ne odgovara
			await OpenAndWait(session, [3, 9, 10]);

			Assert.Equal(DoorOpenOutcomes.ModuleUnavailable, session.LastOutcomeByDoor[10]);   // preskočena, bez slanja
			Assert.Equal([3, 10, 3, 9], controller.Opened);
			// 3 je javio zatvoreno; 10 je ostao otvoren od prvog otvaranja, a 9 nije ni poslat.
			Assert.Equal([10], session.DoorsPossiblyOpen());

			var restarted = OpenJournal();                                   // „pad" usred sesije
			Assert.True(restarted.TryGet(__sessionId, out var record));
			Assert.Equal([10], record.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!.DoorsNotClosed!);
		}

		[Fact]
		public async Task Command_not_sent_is_ModuleUnavailable_and_skips_rest_of_module()
		{
			var controller = new FakeController(8);
			controller.Attempts[1] = DoorOpenAttempt.NotSent;
			var session = await Active(controller);

			await OpenAndWait(session, [1, 2, 9]);

			var outcomes = Outcomes(session.GetResult());
			Assert.Equal(DoorOpenOutcomes.ModuleUnavailable, outcomes[1]);
			Assert.Equal(DoorOpenOutcomes.ModuleUnavailable, outcomes[2]);
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, outcomes[9]);
			Assert.Equal([1, 9], controller.Opened);
		}

		[Fact]
		public async Task Sequence_grows_with_every_visible_entry_and_status_follows()
		{
			var controller = new FakeController(8);
			controller.Attempts[9] = new DoorOpenAttempt(true, null);
			var session = await Active(controller);

			await OpenAndWait(session, [1, 9, 10]);

			var result = session.GetResult(includeDoorStates: true);
			// prijava 1, vrata 1 → 2, stanje vrata 1 → 3, vrata 9 → 4, greška modula 2 → 5, stanje vrata 9 → 6, vrata 10 → 7
			// (komanda nije poslata, pa stanje ne menja)
			Assert.Equal([2, 4, 7], result.Openings.Select(o => o.Sequence));
			Assert.Equal([5], result.ModuleErrors.Select(e => e.Sequence));
			Assert.Equal([(3, 1, DoorStateValues.Open), (6, 9, DoorStateValues.Unknown)],
						 result.DoorStates!.Select(d => (d.Sequence, d.DoorNumber, d.State)));
			Assert.Null(result.DoorStatesBaselineAtUtc);
			Assert.Equal(7, result.LastSequence);
			Assert.Equal(7, _status.Current.OperationSequence);
		}

		[Fact]
		public async Task All_opens_every_door_including_service_door_once()
		{
			var controller = new FakeController(8);
			var session = await Active(controller, lockerBoxCount: 12);

			await OpenAndWait(session, null, all: true);

			Assert.Equal(Enumerable.Range(1, 12), controller.Opened);
		}

		[Fact]
		public async Task Repeated_doors_in_request_open_once_and_invalid_doors_are_rejected()
		{
			var controller = new FakeController(8);
			var session = await Active(controller);

			await OpenAndWait(session, [3, 3, 4]);
			Assert.Equal([3, 4], controller.Opened);

			Assert.Equal(AgentResultCodes.InvalidDoor, (await session.StartOpenDoorsAsync([17], false, DoorOpenSources.Portal)).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidDoor, (await session.StartOpenDoorsAsync([0], false, DoorOpenSources.Portal)).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidDoor, (await session.StartOpenDoorsAsync([], false, DoorOpenSources.Portal)).ResultCode);
		}

		[Fact]
		public async Task Only_one_opening_at_a_time_and_end_waits_for_it_with_Busy()
		{
			var controller = new FakeController(8);
			var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			controller.BeforeOpen = _ => { reached.TrySetResult(); return release.Task; };
			var session = await Active(controller);

			var first = await session.StartOpenDoorsAsync([1, 2], false, DoorOpenSources.Portal, "r1");
			await reached.Task;

			Assert.True(session.IsOpening);
			Assert.Equal(AgentResultCodes.Busy, (await session.StartOpenDoorsAsync([3], false, DoorOpenSources.Screen)).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await session.EndFromPortalAsync()).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await session.EndFromScreenAsync()).ResultCode);

			release.SetResult();
			await first.Completion!;
			Assert.False(session.IsOpening);
			Assert.Equal([1, 2], controller.Opened);
		}

		[Fact]
		public async Task Intent_is_on_disk_before_controller_call_but_not_visible_to_Agent()
		{
			var controller = new FakeController(8);
			var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			controller.BeforeOpen = _ => { reached.TrySetResult(); return release.Task; };
			var session = await Active(controller);

			var start = await session.StartOpenDoorsAsync([5], false, DoorOpenSources.Portal, "r1");
			await reached.Task;

			var onDisk = ReadSessionFile();
			var intent = Assert.Single(onDisk.Openings);
			Assert.Equal(5, intent.DoorNumber);
			Assert.Equal(DoorOpenOutcomes.OutcomeUnknown, intent.Outcome);
			Assert.True(intent.Sequence > onDisk.LastSequence);
			Assert.Empty(session.GetResult().Openings);
			Assert.Equal(1, _status.Current.OperationSequence);

			release.SetResult();
			await start.Completion!;
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, Assert.Single(ReadSessionFile().Openings).Outcome);
		}

		/// <summary>
		/// Agent koji na objavu operacije odmah pita GetCommandResult mora naći zapis sesije; bez upisa se operacija ne objavljuje.
		/// </summary>
		[Fact]
		public async Task Start_publishes_operation_only_after_session_record_exists()
		{
			var journal = OpenJournal();
			var session = Create(new FakeController(8), journal);
			var recordAtPublish = new List<bool>();
			using var subscription = _status.Subscribe(snapshot => {
				if (snapshot.ActiveOperationId == __sessionId) {
					recordAtPublish.Add(journal.TryGet(__sessionId, out _));
				}
			});

			Assert.True(await session.StartAsync());
			await session.MarkWorkflowEnteredAsync();

			Assert.NotEmpty(recordAtPublish);
			Assert.All(recordAtPublish, Assert.True);
		}

		[Fact]
		public async Task Journal_that_cannot_write_means_NotStarted_and_no_controller_call()
		{
			var controller = new FakeController(8);
			var notStarted = Create(controller, new AgentOperationJournal("", logger: null, _time));
			Assert.False(await notStarted.StartAsync());
			Assert.Null(_status.Current.ActiveOperationId);
			// Početak bez potvrde na disku ne otvara ništa.
			Assert.Equal(AgentResultCodes.NotReady, (await notStarted.StartOpenDoorsAsync([1], false, DoorOpenSources.Portal)).ResultCode);

			var journal = OpenJournal();
			var session = await Active(controller, journal);
			journal.FailWrite = _ => true;    // disk otkaže posle početka: namera se ne upisuje, pa se vrata ne otvaraju

			await OpenAndWait(session, [1, 2]);

			Assert.Equal(DoorOpenOutcomes.NotStarted, session.LastOutcomeByDoor[1]);
			Assert.Equal(DoorOpenOutcomes.NotStarted, session.LastOutcomeByDoor[2]);
			Assert.Empty(controller.Opened);
			journal.FailWrite = null;
		}

		[Fact]
		public async Task Portal_opening_has_its_own_journal_record()
		{
			var journal = OpenJournal();
			var session = await Active(new FakeController(8), journal);

			await OpenAndWait(session, [1, 2], requestId: "r1");

			Assert.True(journal.TryGet("r1", out var record));
			Assert.Equal(AgentCommands.OpenDoors, record.Command);
			Assert.Equal(AgentResultCodes.Completed, record.ResultCode);
			var result = record.Result!.Value.Deserialize<OpenDoorsResult>(AgentJson.Options)!;
			Assert.True(result.Finished);
			Assert.Equal([1, 2], result.Openings.Select(o => o.DoorNumber));
			Assert.All(result.Openings, o => Assert.Equal("r1", o.RequestId));
			Assert.Equal([1, 2], session.GetOpenDoorsResult("r1")!.Openings.Select(o => o.DoorNumber));
			Assert.Null(session.GetOpenDoorsResult("r2"));
		}

		[Fact]
		public async Task Serial_gap_is_kept_before_every_command_and_NCU_has_none()
		{
			var serial = new FakeController(8);
			var session = await Active(serial, commandGap: TimeSpan.FromSeconds(2.5));
			await OpenAndWait(session, [1, 2, 3]);
			await session.EndFromScreenAsync();

			// tri otvaranja i dva modula na kraju; prva komanda čeka ceo razmak
			Assert.Equal(5, _delays.Count);
			Assert.All(_delays, d => Assert.InRange(d, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.5)));
			Assert.Equal(TimeSpan.FromSeconds(2.5), _delays.First());

			_delays.Clear();
			var ncu = new FakeController(16);
			var ncuSession = await Active(ncu, journal: OpenJournal(Path.Combine(_dir.FullName, "ncu")));
			await OpenAndWait(ncuSession, [1, 2, 3]);
			Assert.Empty(_delays);
		}

		[Fact]
		public async Task Door_watcher_is_paused_before_every_command()
		{
			var controller = new FakeController(8);
			int pauses = 0;
			var session = Create(controller, pauseDoorWatcher: () => { Interlocked.Increment(ref pauses); return Task.CompletedTask; });
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();
			await session.SubmitPresenceCodeAsync(__code);

			await OpenAndWait(session, [1, 2]);

			Assert.Equal(2, pauses);
		}

		// --- rok neaktivnosti ---

		[Fact]
		public async Task Idle_timeout_ends_session_and_touch_extends_it()
		{
			var session = await Active(new FakeController(8));

			_time.Now += TimeSpan.FromSeconds(500);
			session.Touch();
			_time.Now += TimeSpan.FromSeconds(500);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServicePhases.Active, session.Phase);

			_time.Now += TimeSpan.FromSeconds(100);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServiceEndModes.IdleTimeout, session.GetResult().EndMode);
		}

		[Fact]
		public async Task Idle_timeout_does_not_run_while_opening()
		{
			var controller = new FakeController(8);
			var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			controller.BeforeOpen = _ => { reached.TrySetResult(); return release.Task; };
			var session = await Active(controller);

			var start = await session.StartOpenDoorsAsync([1], false, DoorOpenSources.Screen);
			await reached.Task;
			_time.Now += TimeSpan.FromSeconds(700);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServicePhases.Active, session.Phase);

			release.SetResult();
			await start.Completion!;
			Assert.Equal(_time.Now.AddSeconds(600), session.IdleDeadline);
		}

		/// <summary>
		/// Rok je prošao, a tajmer (otkucaj) to još nije video: dodir ne produžava sesiju (Codex v4 F1, 26.11.2026). Ranije je
		/// dodir pomerao rok za ceo interval, pa je istekla sesija nastavljala da radi.
		/// </summary>
		[Fact]
		public async Task Touch_after_the_idle_deadline_does_not_extend_the_session()
		{
			var session = await Active(new FakeController(8));
			var deadline = session.IdleDeadline;

			_time.Now = deadline + TimeSpan.FromSeconds(1);
			session.Touch();

			Assert.Equal(deadline, session.IdleDeadline);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServiceEndModes.IdleTimeout, session.GetResult().EndMode);
		}

		/// <summary>Otvaranje (ekran ili portal) posle roka, pre otkucaja tajmera: vrata se ne otvaraju, sesija se završava odmah.</summary>
		[Theory]
		[InlineData(DoorOpenSources.Screen)]
		[InlineData(DoorOpenSources.Portal)]
		public async Task Opening_after_the_idle_deadline_is_refused_and_ends_the_session(string source)
		{
			var controller = new FakeController(8);
			var session = await Active(controller);
			_time.Now = session.IdleDeadline + TimeSpan.FromSeconds(1);

			var start = await session.StartOpenDoorsAsync([1], all: false, source, source == DoorOpenSources.Portal ? "r1" : null);

			Assert.Equal(AgentResultCodes.NoServiceSession, start.ResultCode);
			await WaitUntilAsync(() => Volatile.Read(ref _endedCalls) == 1);	// kraj upisan u dnevnik
			Assert.Equal(RemoteServiceEndModes.IdleTimeout, session.GetResult().EndMode);
			Assert.Empty(controller.Opened);
		}

		/// <summary>
		/// Kraj sa ekrana važi samo za spisak vrata koji je serviser video (Codex v4 F1, 26.11.2026): otvaranje iz portala
		/// završeno između prikaza spiska i potvrde vraća <see cref="RemoteServiceSession.EndPromptOutdated"/>, a sesija traje.
		/// </summary>
		[Fact]
		public async Task Screen_end_with_an_outdated_door_list_does_not_end_the_session()
		{
			var session = await Active(new FakeController(8));
			Assert.Empty(session.DoorsPossiblyOpen(out var shown));
			await OpenAndWait(session, [3]);

			var (code, result) = await session.EndFromScreenAsync(shown);

			Assert.Equal(RemoteServiceSession.EndPromptOutdated, code);
			Assert.Null(result);
			Assert.Equal(RemoteServicePhases.Active, session.Phase);
			Assert.Equal([3], session.DoorsPossiblyOpen(out var current));
			Assert.Equal(AgentResultCodes.Completed, (await session.EndFromScreenAsync(current)).ResultCode);
		}

		// --- kraj ---

		[Fact]
		public async Task Screen_end_reads_every_module_once_and_lists_doors_not_closed()
		{
			var controller = new FakeController(8);
			controller.OpenDoorsAtEnd.Add(3);
			controller.SilentModules.Add(2);
			var journal = OpenJournal();
			var session = await Active(controller, journal, lockerBoxCount: 20);
			await OpenAndWait(session, [3]);

			var (code, result) = await session.EndFromScreenAsync();

			Assert.Equal(AgentResultCodes.Completed, code);
			Assert.Equal(RemoteServiceEndModes.ScreenConfirmed, result!.EndMode);
			Assert.Equal(RemoteServicePhases.Ended, result.Phase);
			Assert.Equal([1, 2, 3], controller.CheckedModules);
			Assert.Equal([3, .. Enumerable.Range(9, 8)], result.DoorsNotClosed!);
			Assert.Equal([2], result.ModuleErrors.Select(e => e.ModuleNumber));
			Assert.Equal(_time.Now, result.EndedAtUtc);
			Assert.Equal(1, _endedCalls);
			Assert.Null(_status.Current.ActiveOperationId);
			Assert.True(journal.TryGet(__sessionId, out var record));
			Assert.Equal(AgentResultCodes.Completed, record.ResultCode);
			Assert.Equal(RemoteServiceEndModes.ScreenConfirmed, ReadSessionFile().EndMode);
		}

		[Fact]
		public async Task Portal_end_after_login_is_PortalConfirmed_and_nothing_is_sent_afterwards()
		{
			var controller = new FakeController(8);
			var session = await Active(controller);
			await OpenAndWait(session, [1]);

			var (_, result) = await session.EndFromPortalAsync();
			Assert.Equal(RemoteServiceEndModes.PortalConfirmed, result!.EndMode);

			Assert.Equal(AgentResultCodes.NoServiceSession, (await session.StartOpenDoorsAsync([2], false, DoorOpenSources.Portal)).ResultCode);
			await session.CheckDeadlinesAsync();
			Assert.Equal([1], controller.Opened);
			Assert.Equal(1, _endedCalls);
		}

		[Fact]
		public async Task Concurrent_ends_get_the_same_result_and_first_mode_wins()
		{
			var session = await Active(new FakeController(8));

			var ends = await Task.WhenAll(session.EndFromScreenAsync(), session.EndFromPortalAsync());

			Assert.All(ends, e => Assert.Equal(AgentResultCodes.Completed, e.ResultCode));
			Assert.Equal(ends[0].Result!.EndMode, ends[1].Result!.EndMode);
			Assert.Equal(1, _endedCalls);
		}

		// --- rezultat i oporavak ---

		[Fact]
		public void Page_returns_entries_after_sequence_in_order_and_flags_the_rest()
		{
			var full = new RemoteServiceResult {
				SessionId = __sessionId,
				Openings = Enumerable.Range(1, 250).Select(i => new DoorOpening { Sequence = i * 2, DoorNumber = i }).ToList(),
				ModuleErrors = [new ModuleError { Sequence = 3, ModuleNumber = 1 }],
				LastSequence = 500,
			};
			full.Openings.Add(new DoorOpening { Sequence = 501, DoorNumber = 7 });  // namera bez ishoda

			var first = RemoteServiceSession.Page(full, afterSequence: null);
			Assert.Equal(RemoteServiceLimits.MaxEntriesPerResult, first.Openings.Count + first.ModuleErrors.Count);
			Assert.True(first.HasMore);
			Assert.Equal(500, first.LastSequence);
			Assert.Single(first.ModuleErrors);

			int seen = first.Openings.Max(o => o.Sequence);
			var second = RemoteServiceSession.Page(full, seen);
			Assert.False(second.HasMore);
			Assert.Equal(51, second.Openings.Count);
			Assert.DoesNotContain(second.Openings, o => o.Sequence > 500);
		}

		[Fact]
		public async Task Restart_mid_opening_ends_session_as_ProcessRestart_and_intent_becomes_OutcomeUnknown()
		{
			var controller = new FakeController(8);
			var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			controller.BeforeOpen = door => {
				if (door == 2) {
					reached.TrySetResult();
					return release.Task;
				}
				return Task.CompletedTask;
			};
			var session = await Active(controller);
			var start = await session.StartOpenDoorsAsync([1, 2], false, DoorOpenSources.Portal, "r1");
			await reached.Task;

			// „Pad": nov dnevnik nad istim folderom, kao start programa.
			var restarted = OpenJournal();

			Assert.True(restarted.TryGet(__sessionId, out var record));
			Assert.Equal(AgentResultCodes.Completed, record.ResultCode);
			var result = record.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!;
			Assert.Equal(RemoteServicePhases.Ended, result.Phase);
			Assert.Equal(RemoteServiceEndModes.ProcessRestart, result.EndMode);
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, Outcomes(result)[1]);
			Assert.Equal(DoorOpenOutcomes.OutcomeUnknown, Outcomes(result)[2]);
			Assert.Equal([1, 2], result.DoorsNotClosed!);
			Assert.True(result.LastSequence > result.Openings.Max(o => o.Sequence));
			Assert.Equal(2, RemoteServiceSession.Page(result, null).Openings.Count);
			Assert.True(restarted.TryGet("r1", out var openRecord));
			Assert.Equal(AgentResultCodes.OutcomeUnknown, openRecord.ResultCode);

			release.SetResult();
			await start.Completion!;
		}

		// --- dnevnik i kvar diska ---

		[Fact]
		public async Task Deadlines_run_only_after_workflow_accepts_the_session()
		{
			var session = Create(new FakeController(8));
			Assert.True(await session.StartAsync());
			_time.Now += TimeSpan.FromSeconds(RemoteServiceLimits.AuthTimeoutSeconds + 30);    // ulazak u workflow kasni

			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServicePhases.AwaitingTechnician, session.Phase);

			await session.MarkWorkflowEnteredAsync();
			Assert.Equal(_time.Now.AddSeconds(RemoteServiceLimits.AuthTimeoutSeconds), session.AuthDeadline);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServicePhases.AwaitingTechnician, session.Phase);

			_time.Now += TimeSpan.FromSeconds(RemoteServiceLimits.AuthTimeoutSeconds);
			await session.CheckDeadlinesAsync();
			Assert.Equal(RemoteServiceEndModes.AuthTimeout, session.GetResult().EndMode);
		}

		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public async Task Start_not_confirmed_by_workflow_is_OutcomeUnknown_after_restart(bool entered)
		{
			var session = Create(new FakeController(8));
			Assert.True(await session.StartAsync());
			if (entered) {
				await session.MarkWorkflowEnteredAsync();
			}

			var restarted = OpenJournal();

			Assert.True(restarted.TryGet(__sessionId, out var record));
			Assert.Equal(!entered, record.StartPending);
			Assert.Equal(entered ? AgentResultCodes.Completed : AgentResultCodes.OutcomeUnknown, record.ResultCode);
			Assert.Equal(RemoteServiceEndModes.ProcessRestart, record.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!.EndMode);
		}

		[Theory]
		[InlineData(DoorOpenSources.Screen)]
		[InlineData(DoorOpenSources.Portal)]
		public async Task Local_service_opens_nothing_before_its_start_is_confirmed(string source)
		{
			var controller = new FakeController(8);
			var session = Create(controller, kind: RemoteServiceKinds.LocalService);
			Assert.True(await session.StartAsync());
			Assert.Equal(RemoteServicePhases.Active, session.Phase);

			Assert.Equal(AgentResultCodes.NotReady, (await session.StartOpenDoorsAsync([1], false, source)).ResultCode);

			await session.MarkWorkflowEnteredAsync();
			await OpenAndWait(session, [1]);
			Assert.Equal([1], controller.Opened);
		}

		[Fact]
		public async Task Agent_sees_only_what_is_on_disk_and_failed_save_is_retried()
		{
			var journal = OpenJournal();
			var session = Create(new FakeController(8), journal);
			Assert.True(await session.StartAsync());
			await session.MarkWorkflowEnteredAsync();
			var before = session.GetResult();
			var publishedBefore = _status.Current.OperationSequence;
			journal.FailWrite = _ => true;

			Assert.Equal(PresenceCodeResult.Rejected, await session.SubmitPresenceCodeAsync("1"));

			// Upis nije na disku: Agent ga ne vidi i redni broj se ne objavljuje (posle pada ga ne bi ni bilo).
			var seen = session.GetResult();
			Assert.Equal(before.LastSequence, seen.LastSequence);
			Assert.Equal(0, seen.FailedAuthAttempts);
			Assert.Equal(publishedBefore, _status.Current.OperationSequence);
			Assert.Equal(1, RemoteServiceLimits.MaxAuthAttempts - session.RemainingAuthAttempts);    // ekran vidi memoriju

			journal.FailWrite = null;
			await WaitUntilAsync(() => session.GetResult().LastSequence > before.LastSequence);
			var saved = session.GetResult();
			Assert.Equal(1, saved.FailedAuthAttempts);
			await WaitUntilAsync(() => _status.Current.OperationSequence == saved.LastSequence);
			var onDisk = JsonSerializer.Deserialize<AgentOperationRecord>(File.ReadAllBytes(Path.Combine(Folder, AgentOperationJournal.FileNameOf(__sessionId))), AgentJson.Options)!;
			Assert.Equal(1, onDisk.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!.FailedAuthAttempts);
		}

		// --- pomoć kuriru ---

		[Fact]
		public async Task Courier_assist_start_writes_its_own_command_and_activity()
		{
			var journal = OpenJournal();
			var session = Create(new FakeController(8), journal, kind: RemoteServiceKinds.CourierAssist);

			Assert.True(await session.StartAsync());
			await session.MarkWorkflowEnteredAsync();

			Assert.True(session.IsCourierAssist);
			Assert.Equal(RemoteServiceKinds.CourierAssist, _status.Current.Activity);
			Assert.True(journal.TryGet(__sessionId, out var record));
			Assert.Equal(AgentCommands.BeginCourierAssist, record.Command);
			Assert.Equal(RemoteServiceKinds.CourierAssist, ReadSessionFile().Kind);
			Assert.Equal(RemoteServiceKinds.CourierAssist, session.GetResult().Kind);
		}

		[Fact]
		public async Task Courier_assist_opens_one_door_from_portal_and_remembers_last_opening()
		{
			var controller = new FakeController(8);
			controller.Attempts[6] = new DoorOpenAttempt(true, DoorStatusCode.Closed);
			var session = await Active(controller, kind: RemoteServiceKinds.CourierAssist);

			await OpenAndWait(session, [5], requestId: "r1");
			Assert.Equal(5, session.LastOpening!.DoorNumber);
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, session.LastOpening.Outcome);

			await OpenAndWait(session, [6], requestId: "r2");
			Assert.Equal(6, session.LastOpening!.DoorNumber);
			Assert.Equal(DoorOpenOutcomes.OpenNotConfirmed, session.LastOpening.Outcome);

			Assert.Equal([5, 6], controller.Opened.ToArray());
			var result = session.GetResult();
			Assert.Equal(RemoteServiceKinds.CourierAssist, result.Kind);
			Assert.Equal(2, result.Openings.Count);
		}

		public static TheoryData<string, int[]?, bool> CourierAssistInvalidOpenings => new() {
			{ DoorOpenSources.Screen, [5], false },        // ekran nema dugmad za otvaranje
			{ DoorOpenSources.Portal, null, true },         // sva vrata
			{ DoorOpenSources.Portal, [5, 6], false },      // više vrata
			{ DoorOpenSources.Portal, [5, 5], false },      // ista vrata dvaput
			{ DoorOpenSources.Portal, [], false },
		};

		[Theory]
		[MemberData(nameof(CourierAssistInvalidOpenings))]
		public async Task Courier_assist_rejects_anything_but_one_door_from_portal_as_InvalidRequest(string source, int[]? doors, bool all)
		{
			var controller = new FakeController(8);
			var session = await Active(controller, kind: RemoteServiceKinds.CourierAssist);

			var start = await session.StartOpenDoorsAsync(doors, all, source, source == DoorOpenSources.Portal ? "r1" : null);

			Assert.Equal(AgentResultCodes.InvalidRequest, start.ResultCode);
			Assert.Null(start.Completion);
			Assert.Empty(controller.Opened);
			Assert.False(session.IsOpening);
			Assert.Equal(1, session.GetResult().LastSequence);     // samo prijava
		}

		[Fact]
		public async Task Courier_assist_door_out_of_range_is_InvalidDoor_and_service_door_is_allowed()
		{
			var controller = new FakeController(8);
			var session = await Active(controller, lockerBoxCount: 16, kind: RemoteServiceKinds.CourierAssist);

			Assert.Equal(AgentResultCodes.InvalidDoor, (await session.StartOpenDoorsAsync([17], false, DoorOpenSources.Portal, "r1")).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidDoor, (await session.StartOpenDoorsAsync([0], false, DoorOpenSources.Portal, "r2")).ResultCode);
			await OpenAndWait(session, [16], requestId: "r3");     // servisna vrata se u ovom zahtevu ne izuzimaju

			Assert.Equal([16], controller.Opened.ToArray());
		}

		[Fact]
		public async Task Courier_assist_before_login_is_TechnicianNotPresent()
		{
			var controller = new FakeController(8);
			var session = Create(controller, kind: RemoteServiceKinds.CourierAssist);
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			Assert.Equal(AgentResultCodes.TechnicianNotPresent, (await session.StartOpenDoorsAsync([5], false, DoorOpenSources.Portal, "r1")).ResultCode);
			Assert.Empty(controller.Opened);
		}

		[Fact]
		public async Task Courier_assist_interrupted_by_restart_is_recovered_with_its_kind()
		{
			var journal = OpenJournal();
			var session = await Active(new FakeController(8), journal, kind: RemoteServiceKinds.CourierAssist);
			await OpenAndWait(session, [3], requestId: "r1");

			var restarted = OpenJournal();

			Assert.True(restarted.TryGet(__sessionId, out var record));
			Assert.Equal(AgentCommands.BeginCourierAssist, record.Command);
			var result = record.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!;
			Assert.Equal(RemoteServiceEndModes.ProcessRestart, result.EndMode);
			Assert.Equal(RemoteServiceKinds.CourierAssist, result.Kind);
			Assert.Equal([3], result.DoorsNotClosed!);
		}

		[Theory]
		[InlineData(AgentCommands.BeginRemoteService, RemoteServiceKinds.RemoteService)]
		[InlineData(AgentCommands.BeginCourierAssist, RemoteServiceKinds.CourierAssist)]
		public void Recovered_record_without_kind_gets_it_from_start_command(string command, string kind)
		{
			// Zapis izdanja pre polja Kind: JSON bez svojstva kind.
			var stored = JsonDocument.Parse($$"""{"sessionId":"{{__sessionId}}","phase":"Active","lastSequence":1}""").RootElement.Clone();
			var record = new AgentOperationRecord {
				RequestId = __sessionId,
				Command = command,
				ResultCode = AgentResultCodes.InProgress,
				Result = stored,
				CreatedUtc = _time.Now,
			};

			var recovered = RemoteServiceSession.RecoverSessionRecord(record);

			Assert.Equal(kind, recovered.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!.Kind);
		}

		// --- stanje vrata (DoorStates) ---

		private static readonly TimeSpan __scan = TimeSpan.FromMilliseconds(10);

		/// <summary>Snimak DoorWatcher-a za 16 vrata: sva zatvorena, osim zadatih.</summary>
		private DoorStatesSnapshot Baseline(params (int Door, bool? IsOpen)[] notClosed)
		{
			var byDoor = Enumerable.Range(1, 16).ToDictionary(d => d, _ => (bool?)false);
			foreach (var (door, isOpen) in notClosed) {
				byDoor[door] = isOpen;
			}
			return new DoorStatesSnapshot(_time.Now.AddSeconds(-20), byDoor);
		}

		private static List<(int Door, string State)> States(RemoteServiceResult result)
			=> result.DoorStates!.Select(d => (d.DoorNumber, d.State)).ToList();

		[Fact]
		public async Task Baseline_writes_only_doors_that_are_not_closed_with_the_round_time()
		{
			var baseline = Baseline((2, true), (3, null));
			var session = Create(new FakeController(8), baseline: baseline);

			Assert.True(await session.StartAsync());
			await session.MarkWorkflowEnteredAsync();

			var result = session.GetResult(includeDoorStates: true);
			Assert.Equal([(2, DoorStateValues.Open), (3, DoorStateValues.Unknown)], States(result));
			Assert.All(result.DoorStates!, d => Assert.Equal(baseline.ReadAtUtc, d.ReadAtUtc));
			Assert.Equal([1, 2], result.DoorStates!.Select(d => d.Sequence));
			Assert.Equal(baseline.ReadAtUtc, result.DoorStatesBaselineAtUtc);
			Assert.Equal(2, result.LastSequence);
			Assert.Equal(2, _status.Current.OperationSequence);
			Assert.Equal(baseline.ReadAtUtc, ReadSessionFile().DoorStatesBaselineAtUtc);
		}

		[Theory]
		[InlineData(RemoteServiceKinds.RemoteService)]
		[InlineData(RemoteServiceKinds.CourierAssist)]
		public async Task Opened_door_is_scanned_until_closed_and_only_changes_are_written(string kind)
		{
			var controller = new FakeController(8);
			controller.SetOpen(5, true);    // vrata ostaju otvorena posle otvaranja
			var session = await Active(controller, kind: kind, scanInterval: __scan);

			await OpenAndWait(session, [5], requestId: "r1");
			await WaitUntilAsync(() => controller.CheckedModules.Count >= 3);

			Assert.Equal([(5, DoorStateValues.Open)], States(session.GetResult(includeDoorStates: true)));    // ponovljeno „otvoreno" nije upis
			Assert.All(controller.CheckedModules, m => Assert.Equal(1, m));            // samo modul otvaranih vrata

			controller.SetOpen(5, false);
			await WaitUntilAsync(() => session.GetResult(includeDoorStates: true).DoorStates!.Count == 2);
			int reads = controller.CheckedModules.Count;
			await Task.Delay(100);

			var result = session.GetResult(includeDoorStates: true);
			Assert.Equal([(5, DoorStateValues.Open), (5, DoorStateValues.Closed)], States(result));
			Assert.Equal(reads, controller.CheckedModules.Count);                     // zatvorena vrata se više ne čitaju
			Assert.Equal(result.LastSequence, result.DoorStates![^1].Sequence);
			Assert.Equal(result.LastSequence, _status.Current.OperationSequence);
		}

		[Fact]
		public async Task Baseline_open_door_is_scanned_without_opening_and_other_modules_are_not_read()
		{
			var controller = new FakeController(8);
			var session = await Active(controller, baseline: Baseline((12, true)), scanInterval: __scan);

			await WaitUntilAsync(() => session.GetResult(includeDoorStates: true).DoorStates!.Count == 2);
			await Task.Delay(50);

			Assert.Equal([(12, DoorStateValues.Open), (12, DoorStateValues.Closed)], States(session.GetResult(includeDoorStates: true)));
			Assert.Equal([2], controller.CheckedModules.Distinct());
			Assert.Single(controller.CheckedModules);
		}

		[Fact]
		public async Task Reopened_door_returns_to_scan()
		{
			var controller = new FakeController(8);
			var session = await Active(controller, scanInterval: __scan);
			await OpenAndWait(session, [5], requestId: "r1");     // kontroler javlja otvoreno, čitanje zatvoreno
			await WaitUntilAsync(() => session.GetResult(includeDoorStates: true).DoorStates!.Count == 2);

			controller.SetOpen(5, true);
			await OpenAndWait(session, [5], requestId: "r2");
			await WaitUntilAsync(() => controller.CheckedModules.Count >= 3);
			controller.SetOpen(5, false);
			await WaitUntilAsync(() => session.GetResult(includeDoorStates: true).DoorStates!.Count == 4);

			Assert.Equal([(5, DoorStateValues.Open), (5, DoorStateValues.Closed), (5, DoorStateValues.Open), (5, DoorStateValues.Closed)],
						 States(session.GetResult(includeDoorStates: true)));
		}

		[Fact]
		public async Task Silent_module_makes_its_doors_Unknown_with_one_module_error()
		{
			var controller = new FakeController(8);
			controller.SetSilent(1, true);
			var session = await Active(controller, baseline: Baseline((3, true)), scanInterval: __scan);

			await WaitUntilAsync(() => session.GetResult(includeDoorStates: true).ModuleErrors.Count == 1);
			await Task.Delay(50);

			var result = session.GetResult(includeDoorStates: true);
			Assert.Equal([(3, DoorStateValues.Open), (1, DoorStateValues.Unknown), (2, DoorStateValues.Unknown),
						  (3, DoorStateValues.Unknown), (4, DoorStateValues.Unknown), (5, DoorStateValues.Unknown),
						  (6, DoorStateValues.Unknown), (7, DoorStateValues.Unknown), (8, DoorStateValues.Unknown)], States(result));
			Assert.Single(result.ModuleErrors);
			Assert.Single(controller.CheckedModules);    // modul bez odgovora se ponovo čita tek posle dužeg razmaka
		}

		[Fact]
		public async Task Module_unavailable_at_start_gets_no_new_module_error_in_scan()
		{
			var controller = new FakeController(8);
			controller.SetSilent(1, true);
			var session = await Active(controller, baseline: Baseline((3, null)), scanInterval: __scan, unavailableModules: [1]);

			await WaitUntilAsync(() => controller.CheckedModules.Count == 1);
			await Task.Delay(50);

			Assert.Empty(session.GetResult(includeDoorStates: true).ModuleErrors);
		}

		[Fact]
		public async Task Opening_has_priority_over_scan()
		{
			var controller = new FakeController(8);
			var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			controller.BeforeOpen = _ => release.Task;
			controller.SetOpen(3, true);
			var session = await Active(controller, baseline: Baseline((3, true)), scanInterval: __scan);
			await WaitUntilAsync(() => controller.CheckedModules.Count >= 2);

			var start = await session.StartOpenDoorsAsync([12, 13], false, DoorOpenSources.Portal, "r1");
			await WaitUntilAsync(() => session.DoorInProgress == 12);
			int reads = controller.CheckedModules.Count;
			await Task.Delay(100);
			Assert.Equal(reads, controller.CheckedModules.Count);

			release.SetResult();
			await start.Completion!;
			await WaitUntilAsync(() => controller.CheckedModules.Count > reads);
		}

		[Fact]
		public async Task End_reading_writes_changes_of_tracked_doors_only()
		{
			var controller = new FakeController(8);
			var session = await Active(controller, baseline: Baseline());
			controller.SetOpen(4, true);

			var (_, ended) = await session.EndFromPortalAsync();

			Assert.Null(ended!.DoorStates);       // odgovor na kraj ne nosi stanje vrata (samo GetCommandResult sa IncludeDoorStates)
			var result = session.GetResult(includeDoorStates: true);
			Assert.Equal([(4, DoorStateValues.Open)], States(result));
			Assert.Equal([4], result.DoorsNotClosed!);
			Assert.True(result.LastSequence > result.DoorStates![0].Sequence);
		}

		[Fact]
		public async Task Without_baseline_end_reading_writes_no_states_for_doors_not_opened()
		{
			var controller = new FakeController(8);
			var session = await Active(controller);
			controller.SetOpen(4, true);

			var (_, ended) = await session.EndFromPortalAsync();

			var result = session.GetResult(includeDoorStates: true);
			Assert.Empty(result.DoorStates!);
			Assert.Null(result.DoorStatesBaselineAtUtc);
			Assert.Equal([4], ended!.DoorsNotClosed!);
		}

		[Fact]
		public async Task Neighbor_found_open_does_not_keep_scanning_after_tracked_door_closes()
		{
			var controller = new FakeController(8);
			controller.SetOpen(3, true);
			var session = await Active(controller, baseline: Baseline((3, true)), scanInterval: __scan);
			await WaitUntilAsync(() => controller.CheckedModules.Count >= 1);

			controller.SetOpen(3, false);
			controller.SetOpen(4, true);     // susedna vrata, sesija ih nije otvarala
			await WaitUntilAsync(() => session.GetResult(includeDoorStates: true).DoorStates!.Count == 3);
			int reads = controller.CheckedModules.Count;
			await Task.Delay(100);

			Assert.Equal([(3, DoorStateValues.Open), (3, DoorStateValues.Closed), (4, DoorStateValues.Open)], States(session.GetResult(includeDoorStates: true)));
			Assert.Equal(reads, controller.CheckedModules.Count);
			var (_, ended) = await session.EndFromPortalAsync();
			Assert.Equal([4], ended!.DoorsNotClosed!);
		}

		[Fact]
		public async Task Scan_waiting_for_bus_gap_yields_to_opening()
		{
			var controller = new FakeController(8);
			var gap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			int delays = 0;
			int readsAtOpen = -1;
			controller.BeforeOpen = _ => {
				readsAtOpen = controller.CheckedModules.Count;
				return Task.CompletedTask;
			};
			// Prvi razmak magistrale je razmak praćenja (prva komanda sesije): zadržava se dok ne stigne otvaranje.
			var session = await Active(controller, baseline: Baseline((3, true)), scanInterval: __scan, commandGap: TimeSpan.FromSeconds(1),
									   delay: _ => Interlocked.Increment(ref delays) == 1 ? gap.Task : Task.CompletedTask);
			await WaitUntilAsync(() => Volatile.Read(ref delays) == 1);

			var start = await session.StartOpenDoorsAsync([12], false, DoorOpenSources.Portal, "r1");
			gap.SetResult();
			await start.Completion!;

			Assert.Equal(0, readsAtOpen);    // praćenje posle razmaka nije čitalo: prva komanda je otvaranje
		}

		[Fact]
		public async Task Screen_end_list_follows_door_readings()
		{
			var controller = new FakeController(8);
			controller.SetOpen(2, true);
			var session = await Active(controller, baseline: Baseline((2, true)), scanInterval: __scan);
			Assert.Equal([2], session.DoorsPossiblyOpen());           // otvorena na početku, bez otvaranja u sesiji

			controller.SetOpen(5, true);
			await OpenAndWait(session, [5], requestId: "r1");
			await WaitUntilAsync(() => session.DoorsPossiblyOpen().Count == 2);
			var shown = session.DoorsPossiblyOpen(out int version);

			controller.SetOpen(2, false);
			controller.SetOpen(5, false);
			controller.SetOpen(6, true);                                // susedna vrata nađena otvorena: nova verzija spiska
			await WaitUntilAsync(() => session.DoorsPossiblyOpen().SequenceEqual([6]));

			Assert.Equal([2, 5], shown);
			Assert.Equal(RemoteServiceSession.EndPromptOutdated, (await session.EndFromScreenAsync(version)).ResultCode);
		}

		[Fact]
		public async Task Sent_opening_invalidates_door_in_DoorWatcher()
		{
			var controller = new FakeController(8);
			controller.Attempts[6] = DoorOpenAttempt.NotSent;
			var invalidated = new ConcurrentQueue<int>();
			var session = Create(controller, invalidateDoorWatcher: invalidated.Enqueue);
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();
			await session.SubmitPresenceCodeAsync(__code);

			await OpenAndWait(session, [5, 6], requestId: "r1");

			Assert.Equal([5], invalidated);     // vrata 6: komanda nije poslata, stanje se ne menja
		}

		[Fact]
		public async Task End_before_login_lists_doors_known_not_closed()
		{
			var controller = new FakeController(8);
			var session = Create(controller, baseline: Baseline((2, true), (3, null)));
			await session.StartAsync();
			await session.MarkWorkflowEnteredAsync();

			var (_, ended) = await session.EndFromPortalAsync();

			Assert.Equal(RemoteServiceEndModes.PortalCancelled, ended!.EndMode);
			Assert.Equal([2, 3], ended.DoorsNotClosed!);
			Assert.Empty(controller.CheckedModules);
		}

		[Fact]
		public void Recovery_lists_doors_by_last_known_state()
		{
			var stored = new RemoteServiceResult {
				SessionId = __sessionId,
				Phase = RemoteServicePhases.Active,
				Openings = [
					new DoorOpening { Sequence = 3, DoorNumber = 5, Outcome = DoorOpenOutcomes.OpenConfirmed },
					new DoorOpening { Sequence = 6, DoorNumber = 7, Outcome = DoorOpenOutcomes.OutcomeUnknown },     // namera bez ishoda
				],
				DoorStates = [
					new DoorStateChange { Sequence = 1, DoorNumber = 2, State = DoorStateValues.Open },              // početno, bez otvaranja
					new DoorStateChange { Sequence = 4, DoorNumber = 5, State = DoorStateValues.Open },
					new DoorStateChange { Sequence = 5, DoorNumber = 5, State = DoorStateValues.Closed },
					new DoorStateChange { Sequence = 2, DoorNumber = 7, State = DoorStateValues.Closed },
				],
				LastSequence = 5,
			};
			var record = new AgentOperationRecord {
				RequestId = __sessionId,
				Command = AgentCommands.BeginRemoteService,
				ResultCode = AgentResultCodes.InProgress,
				Result = AgentJson.ToResult(stored),
				CreatedUtc = _time.Now,
			};

			var recovered = RemoteServiceSession.RecoverSessionRecord(record).Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!;

			Assert.Equal([2, 7], recovered.DoorsNotClosed!);
			// namera bez ishoda: vrata 7 su posle „zatvoreno" nepoznata (nov upis pre kraja)
			var unknown = recovered.DoorStates![^1];
			Assert.Equal((7, 7, DoorStateValues.Unknown), (unknown.Sequence, unknown.DoorNumber, unknown.State));
			Assert.Equal(8, recovered.LastSequence);
		}

		[Fact]
		public void Page_counts_door_states_with_other_entries()
		{
			var full = new RemoteServiceResult {
				SessionId = __sessionId,
				Openings = [new DoorOpening { Sequence = 2, DoorNumber = 1 }],
				DoorStates = Enumerable.Range(1, 250).Select(i => new DoorStateChange { Sequence = i == 1 ? 1 : i + 1, DoorNumber = i, State = DoorStateValues.Open }).ToList(),
				DoorStatesBaselineAtUtc = _time.Now,
				LastSequence = 251,
			};

			var first = RemoteServiceSession.Page(full, afterSequence: null, includeDoorStates: true);
			Assert.Equal(RemoteServiceLimits.MaxEntriesPerResult, first.Openings.Count + first.DoorStates!.Count);
			Assert.Single(first.Openings);
			Assert.True(first.HasMore);
			Assert.Equal(_time.Now, first.DoorStatesBaselineAtUtc);

			var second = RemoteServiceSession.Page(full, first.DoorStates!.Max(d => d.Sequence), includeDoorStates: true);
			Assert.Equal(51, second.DoorStates!.Count);
			Assert.False(second.HasMore);

			// Agent pre DoorStates: stanje vrata se izbacuje pre podele na strane, pa nema „još upisa" bez novih upisa.
			var old = RemoteServiceSession.Page(full, afterSequence: null);
			Assert.Single(old.Openings);
			Assert.Null(old.DoorStates);
			Assert.Null(old.DoorStatesBaselineAtUtc);
			Assert.False(old.HasMore);
			Assert.Equal(251, old.LastSequence);
		}

		[Fact]
		public void Recovery_puts_end_after_door_state_entries()
		{
			var stored = new RemoteServiceResult {
				SessionId = __sessionId,
				Phase = RemoteServicePhases.Active,
				DoorStates = [new DoorStateChange { Sequence = 7, DoorNumber = 3, State = DoorStateValues.Closed }],
				LastSequence = 7,
			};
			var record = new AgentOperationRecord {
				RequestId = __sessionId,
				Command = AgentCommands.BeginRemoteService,
				ResultCode = AgentResultCodes.InProgress,
				Result = AgentJson.ToResult(stored),
				CreatedUtc = _time.Now,
			};

			var recovered = RemoteServiceSession.RecoverSessionRecord(record).Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!;

			Assert.Equal(8, recovered.LastSequence);
			Assert.Single(recovered.DoorStates!);
		}
	}
}