using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.AgentCommunication;
using TopPos.Kiosk.Workflow;
using TopPos.LockController;
using Xunit;
using FakeController = TopPos.Kiosk.Tests.RemoteServiceSessionTests.FakeController;
using S = TopPos.Kiosk.Workflow.WorkflowState;
using T = TopPos.Kiosk.Workflow.WorkflowTrigger;

namespace TopPos.Kiosk.Tests
{
	/// <summary>
	/// Komande servisne sesije (<see cref="AgentCommands.BeginRemoteService"/>, <see cref="AgentCommands.OpenDoors"/>,
	/// <see cref="AgentCommands.EndRemoteService"/>, <see cref="AgentCommands.GetCommandResult"/>): mašina, koordinator, izvor
	/// statusa, dnevnik i host workflow-a su povezani kao u aplikaciji; kontroler je lažan.
	/// </summary>
	public class RemoteServiceCommandsTests : IDisposable
	{
		private const string __code = "123456";
		private static readonly TimeSpan __wait = TimeSpan.FromSeconds(5);
		private static readonly AgentPeer __peer = new(1, "S-1-5-18", 4242);

		private sealed class ManualTime(DateTimeOffset now) : TimeProvider
		{
			public DateTimeOffset Now { get; set; } = now;

			public override DateTimeOffset GetUtcNow() => Now;
		}

		private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("toppos-remote-commands-");

		// Upis dnevnika posle odgovora (npr. zapis kraja otvaranja) može još da traje u pozadini.
		public void Dispose()
		{
			for (int attempt = 1; ; attempt++) {
				try {
					_dir.Delete(recursive: true);
					return;
				}
				catch (IOException) when (attempt < 50) {
					Thread.Sleep(50);
				}
			}
		}

		private string JournalFolder => Path.Combine(_dir.FullName, "AgentOperations");

		private sealed class Kiosk
		{
			public required WorkflowMachine M { get; init; }
			public required KioskStatusSource Status { get; init; }
			public required KioskOperationCoordinator C { get; init; }
			public required AgentOperationJournal Journal { get; init; }
			public required RemoteServiceManager Manager { get; init; }
			public required AgentCommandDispatcher Dispatcher { get; init; }
			public required FakeController Controller { get; init; }
			public required ManualTime Time { get; init; }
			public int ShutdownRequests;

			public AgentRequest Request<TPayload>(string command, TPayload payload, string? requestId = null) => new() {
				RequestId = requestId ?? Guid.NewGuid().ToString("N"),
				LockerId = TestAgentClient.LockerId,
				ClientInstanceId = Status.ClientInstanceId,
				Command = command,
				IssuedAtUtc = Time.Now,
				ExpiresAtUtc = Time.Now.AddSeconds(AgentProtocol.MaxRequestTtlSeconds),
				Payload = JsonSerializer.SerializeToElement(payload, AgentJson.Options),
				Reason = "test",
			};

			public AgentRequest Begin(string code = __code, List<LayoutBox>? layout = null, int idle = 600, string? requestId = null)
				=> Request(AgentCommands.BeginRemoteService,
						   new BeginRemoteServicePayload { IdleTimeoutSeconds = idle, PresenceCode = code, Layout = layout ?? Layout(16) }, requestId);

			public AgentRequest Courier(string code = __code, int idle = CourierAssistLimits.DefaultIdleTimeoutSeconds, string? requestId = null)
				=> Request(AgentCommands.BeginCourierAssist, new BeginCourierAssistPayload { IdleTimeoutSeconds = idle, PresenceCode = code }, requestId);

			public AgentRequest Open(string sessionId, List<int>? doors = null, bool all = false, string? requestId = null)
				=> Request(AgentCommands.OpenDoors, new OpenDoorsPayload { SessionId = sessionId, DoorNumbers = doors, All = all }, requestId);

			public AgentRequest End(string sessionId) => Request(AgentCommands.EndRemoteService, new EndRemoteServicePayload { SessionId = sessionId });

			/// <summary>Upit bez ClientInstanceId i roka (radi i posle restarta kioska).</summary>
			public AgentRequest Result(string requestId, int? afterSequence = null, bool includeDoorStates = false) => new() {
				RequestId = Guid.NewGuid().ToString("N"),
				LockerId = TestAgentClient.LockerId,
				Command = AgentCommands.GetCommandResult,
				Payload = JsonSerializer.SerializeToElement(new GetCommandResultPayload {
					RequestId = requestId, AfterSequence = afterSequence, IncludeDoorStates = includeDoorStates,
				}, AgentJson.Options),
			};

			public AgentRequest Shutdown(string? requestId = null)
				=> Request(AgentCommands.ShutdownApplication, new ShutdownApplicationPayload { Purpose = ShutdownPurposes.Restart }, requestId);

			/// <summary>Odgovor kakav ide u pipe: odložen odgovor se čeka.</summary>
			public async Task<AgentCommandResult> Send(AgentRequest request)
			{
				var result = Dispatcher.Dispatch(request, __peer)!;
				return result.Pending is { } pending ? await pending.WaitAsync(__wait) : result;
			}

			public async Task<string> BeginActive(bool courier = false)
			{
				var begin = courier ? Courier() : Begin();
				Assert.Equal(AgentResultCodes.Completed, (await Send(begin)).ResultCode);
				Assert.Equal(PresenceCodeResult.Accepted, await Manager.Current!.SubmitPresenceCodeAsync(__code));
				return begin.RequestId;
			}
		}

		private static List<LayoutBox> Layout(int doors)
			=> Enumerable.Range(1, doors).Select(d => new LayoutBox { DoorNumber = d, Size = BoxSizes.M, Column = (d - 1) / 8 + 1, Row = (d - 1) % 8 + 1 }).ToList();

		private async Task<Kiosk> StartKiosk(bool started = true, string lifecycle = KioskLifecycles.Ready, bool? operational = true,
											 IReadOnlyList<int>? unavailableModules = null, Func<RemoteServiceSession, ValueTask>? showSession = null,
											 Func<IRemoteServiceHost, IRemoteServiceHost>? wrapHost = null, DoorStatesSnapshot? doorStates = null,
											 TimeSpan? doorScanInterval = null, int serviceDoorNumber = 0, Func<Task>? pauseDoorWatcher = null)
		{
			var time = new ManualTime(DateTimeOffset.UtcNow);
			var status = new KioskStatusSource(TestAgentClient.LockerId, logger: null, time);
			var coordinator = new KioskOperationCoordinator(status, logger: null);
			var m = Mk.Machine(new WorkflowContext());
			m.OnTransitioned((source, destination) => coordinator.OnWorkflowTransition(source, destination));
			m.OnTransitioned(destination => status.SetWorkflowState(destination));
			m.OnEntry(S.Start, () => coordinator.CompleteCleanup(() => Task.CompletedTask));
			var journal = new AgentOperationJournal(JournalFolder, logger: null, time);
			journal.Initialize(RemoteServiceManager.Recoverers);
			var controller = new FakeController(8);
			var host = new WorkflowRemoteServiceHost(m, coordinator, () => unavailableModules ?? [], pauseDoorWatcher ?? (() => Task.CompletedTask), logger: null, showSession,
													 () => doorStates);
			var manager = new RemoteServiceManager(journal, status, controller, wrapHost?.Invoke(host) ?? host,
												   new RemoteServiceSettings { LockerBoxCount = 16, DeadlineCheckInterval = null, DoorScanInterval = doorScanInterval,
																			   ServiceDoorNumber = serviceDoorNumber },
												   logger: null, time,
												   delay: _ => Task.CompletedTask);
			Kiosk? kiosk = null;
			var dispatcher = new AgentCommandDispatcher([
								new ShutdownApplicationHandler(status, source => coordinator.TryBeginOperation(m, WorkflowStatusRules.AgentRole, source, alsoBeforeFirstStart: true),
																() => Interlocked.Increment(ref kiosk!.ShutdownRequests), logger: null),
								new BeginRemoteServiceHandler(manager),
								new BeginCourierAssistHandler(manager),
								new OpenDoorsHandler(manager),
								new EndRemoteServiceHandler(manager),
							], logger: null, time, queries: [new GetCommandResultHandler(manager)]);
			kiosk = new Kiosk { M = m, Status = status, C = coordinator, Journal = journal, Manager = manager, Dispatcher = dispatcher, Controller = controller, Time = time };
			status.SetOperational(operational);
			if (started) {
				await m.FireAsync(T.Reset);
			}
			status.SetLifecycle(lifecycle);
			return kiosk;
		}

		private static T2 Read<T2>(AgentCommandResult result) where T2 : class
			=> result.Result!.Value.Deserialize<T2>(AgentJson.Options)!;

		private static async Task WaitUntilAsync(Func<bool> condition)
		{
			var deadline = DateTime.UtcNow + __wait;
			while (!condition()) {
				Assert.True(DateTime.UtcNow < deadline, "uslov nije ispunjen u roku");
				await Task.Delay(20);
			}
		}

		// ─── DoorStates ────────────────────────────────────────────────────────────

		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public async Task Door_states_start_from_DoorWatcher_and_changes_reach_Agent_after_sequence(bool courier)
		{
			var baselineAt = DateTimeOffset.UtcNow.AddSeconds(-30);
			var byDoor = Enumerable.Range(1, 16).ToDictionary(d => d, d => (bool?)(d == 5));
			var k = await StartKiosk(doorStates: new DoorStatesSnapshot(baselineAt, byDoor), doorScanInterval: TimeSpan.FromMilliseconds(10));
			k.Controller.SetOpen(5, true);

			var begin = courier ? k.Courier() : k.Begin();
			var startedResponse = await k.Send(begin);
			var started = Read<RemoteServiceResult>(startedResponse);
			AssertWithoutDoorStates(startedResponse);    // odgovor na Begin ne nosi stanje vrata
			Assert.Equal(started.LastSequence, k.Status.Current.OperationSequence);

			var baseline = Read<RemoteServiceResult>(await k.Send(k.Result(begin.RequestId, includeDoorStates: true)));
			Assert.Equal(baselineAt, baseline.DoorStatesBaselineAtUtc);
			Assert.Equal([(5, DoorStateValues.Open)], baseline.DoorStates!.Select(d => (d.DoorNumber, d.State)));
			Assert.Equal(started.LastSequence, baseline.LastSequence);

			k.Controller.SetOpen(5, false);     // vrata zatvorena pre prijave: praćenje radi od početka sesije
			await WaitUntilAsync(() => k.Status.Current.OperationSequence > started.LastSequence);

			var changes = Read<RemoteServiceResult>(await k.Send(k.Result(begin.RequestId, afterSequence: started.LastSequence, includeDoorStates: true)));
			Assert.Equal([(5, DoorStateValues.Closed)], changes.DoorStates!.Select(d => (d.DoorNumber, d.State)));
			Assert.Empty(changes.Openings);
			Assert.Equal(changes.LastSequence, k.Status.Current.OperationSequence);

			// Agent bez IncludeDoorStates: ni stanja ni početnog vremena; LastSequence i dalje poslednji upis.
			var oldResponse = await k.Send(k.Result(begin.RequestId));
			AssertWithoutDoorStates(oldResponse);
			var old = Read<RemoteServiceResult>(oldResponse);
			Assert.False(old.HasMore);
			Assert.Equal(changes.LastSequence, old.LastSequence);
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(begin.RequestId))).ResultCode);
		}

		// Svojstava stanja vrata nema u JSON-u odgovora (Agent pre DoorStates ih ne vidi ni kao prazna).
		private static void AssertWithoutDoorStates(AgentCommandResult response)
		{
			Assert.False(response.Result!.Value.TryGetProperty("doorStates", out _));
			Assert.False(response.Result!.Value.TryGetProperty("doorStatesBaselineAtUtc", out _));
		}

		// ─── BeginRemoteService ────────────────────────────────────────────────────

		[Fact]
		public async Task Begin_on_free_Start_enters_RemoteService_as_Agent_and_awaits_technician()
		{
			var k = await StartKiosk(unavailableModules: [2]);
			var begin = k.Begin();

			var result = await k.Send(begin);

			Assert.Equal(AgentResultCodes.Completed, result.ResultCode);
			var session = Read<RemoteServiceResult>(result);
			Assert.Equal(begin.RequestId, session.SessionId);
			Assert.Equal(RemoteServicePhases.AwaitingTechnician, session.Phase);
			Assert.Equal([2], session.UnavailableModulesAtStart);
			Assert.Contains("nedostupni moduli: 2", result.Message);
			Assert.Equal(S.RemoteService, k.M.State);
			var status = k.Status.Current;
			Assert.True(status.Busy);
			Assert.Equal(WorkflowStatusRules.AgentRole, status.Role);
			Assert.Equal(begin.RequestId, status.ActiveOperationId);
			Assert.Equal(RemoteServiceKinds.RemoteService, status.Activity);
			Assert.True(k.C.IsActive(k.C.Owner!));
			Assert.True(k.Journal.TryGet(begin.RequestId, out var record));
			Assert.DoesNotContain(__code, record.Fingerprint);
		}

		[Fact]
		public async Task Session_page_is_shown_before_Begin_is_Completed()
		{
			RemoteServiceSession? shown = null;
			var k = await StartKiosk(showSession: session => { shown = session; return ValueTask.CompletedTask; });
			var begin = k.Begin();

			var result = k.Dispatcher.Dispatch(begin, __peer)!;
			var completed = await result.Pending!.WaitAsync(__wait);

			Assert.Equal(AgentResultCodes.Completed, completed.ResultCode);
			Assert.Same(k.Manager.Current, shown);
			Assert.Equal(begin.RequestId, shown!.SessionId);
		}

		[Fact]
		public async Task Begin_does_not_check_operational_state()
		{
			var k = await StartKiosk(operational: false);

			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.Begin())).ResultCode);
		}

		[Fact]
		public async Task Begin_is_refused_when_kiosk_is_busy_not_ready_or_shutting_down()
		{
			var busy = await StartKiosk();
			var local = busy.C.TryBegin(busy.M, KioskLeaseMode.WorkflowSession, "Client", "test");
			Assert.Equal(AgentResultCodes.Busy, (await busy.Send(busy.Begin())).ResultCode);
			Assert.Same(local, busy.C.Owner);

			var idle = await StartKiosk(started: false);
			Assert.Equal(AgentResultCodes.NotReady, (await idle.Send(idle.Begin())).ResultCode);

			var shutting = await StartKiosk(lifecycle: KioskLifecycles.ShuttingDown);
			Assert.Equal(AgentResultCodes.ShuttingDown, (await shutting.Send(shutting.Begin())).ResultCode);
			Assert.Null(shutting.C.Owner);
		}

		[Theory]
		[InlineData(59, __code)]
		[InlineData(1801, __code)]
		[InlineData(600, "123")]
		[InlineData(600, "12345678901")]
		[InlineData(600, "12a456")]
		public async Task Begin_with_invalid_idle_timeout_or_code_is_InvalidRequest(int idle, string code)
		{
			var k = await StartKiosk();

			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Begin(code, idle: idle))).ResultCode);
			Assert.Null(k.C.Owner);
		}

		[Fact]
		public async Task Begin_without_layout_is_InvalidRequest()
		{
			var k = await StartKiosk();
			var request = k.Request(AgentCommands.BeginRemoteService, new BeginRemoteServicePayload { IdleTimeoutSeconds = 600, PresenceCode = __code });

			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(request)).ResultCode);
		}

		public static TheoryData<List<LayoutBox>> MalformedLayouts() => new() {
			new List<LayoutBox>(),
			new List<LayoutBox> { new() { DoorNumber = 1, Size = "M", Column = 1, Row = 1 }, new() { DoorNumber = 1, Size = "S", Column = 1, Row = 2 } },
			new List<LayoutBox> { new() { DoorNumber = 0, Size = "M", Column = 1, Row = 1 } },
			new List<LayoutBox> { new() { DoorNumber = 1, Size = "XL", Column = 1, Row = 1 } },
			new List<LayoutBox> { new() { DoorNumber = 1, Size = "M", Column = 0, Row = 1 } },
		};

		[Theory]
		[MemberData(nameof(MalformedLayouts))]
		public async Task Begin_with_malformed_layout_is_InvalidDoor(List<LayoutBox> layout)
		{
			var k = await StartKiosk();

			Assert.Equal(AgentResultCodes.InvalidDoor, (await k.Send(k.Begin(layout: layout))).ResultCode);
			Assert.Null(k.C.Owner);
			Assert.Equal(S.Start, k.M.State);
		}

		[Fact]
		public async Task Doors_above_locker_box_count_are_dropped_from_layout_and_listed()
		{
			var k = await StartKiosk();

			var result = await k.Send(k.Begin(layout: Layout(20)));

			Assert.Equal(AgentResultCodes.Completed, result.ResultCode);
			Assert.Equal([17, 18, 19, 20], Read<RemoteServiceResult>(result).IgnoredDoors);
			Assert.Equal(16, k.Manager.Current!.Layout.Count);
		}

		[Fact]
		public async Task Repeated_Begin_returns_the_same_session_and_different_content_conflicts()
		{
			var k = await StartKiosk();
			var begin = k.Begin();
			await k.Send(begin);

			var repeated = await k.Send(begin);
			Assert.Equal(AgentResultCodes.Completed, repeated.ResultCode);
			Assert.Equal(begin.RequestId, Read<RemoteServiceResult>(repeated).SessionId);

			var conflict = k.Begin(code: "654321", requestId: begin.RequestId);
			Assert.Equal(AgentResultCodes.DuplicateConflict, (await k.Send(conflict)).ResultCode);
			Assert.Equal(begin.RequestId, k.Manager.Current!.SessionId);
		}

		// ─── BeginCourierAssist ────────────────────────────────────────────────────

		// ─── LocalService (servisni ključ) ─────────────────────────────────────

		private static async Task<AgentCommandResult> BeginLocal(Kiosk k, List<LayoutBox>? layout = null, string? attemptId = null, int idle = 600,
																 Func<bool>? tryCommitStart = null)
		{
			var result = k.Manager.BeginLocalService(attemptId ?? Guid.NewGuid().ToString(), layout, idle, tryCommitStart);
			return result.Pending is { } pending ? await pending.WaitAsync(__wait) : result;
		}

		[Fact]
		public async Task Local_service_starts_active_without_presence_code_and_is_read_like_a_remote_session()
		{
			var k = await StartKiosk();

			var started = await BeginLocal(k, attemptId: "attempt-1");

			Assert.Equal(AgentResultCodes.Completed, started.ResultCode);
			var result = Read<RemoteServiceResult>(started);
			Assert.Equal(RemoteServiceKinds.LocalService, result.Kind);
			Assert.Equal(RemoteServicePhases.Active, result.Phase);
			Assert.Equal(result.StartedAtUtc, result.AuthenticatedAtUtc);
			Assert.Equal(0, result.FailedAuthAttempts);
			Assert.Equal("attempt-1", result.UnlockAttemptId);
			Assert.Equal("attempt-1", result.SessionId);		// SessionId = AttemptId (dogovor sa ServiceAgent-om 27.12.2026)
			Assert.Equal(S.RemoteService, k.M.State);
			Assert.Equal(RemoteServiceKinds.LocalService, k.Status.Current.Activity);
			Assert.Equal(result.SessionId, k.Status.Current.ActiveOperationId);
			Assert.True(k.Manager.Current!.IsLocalService);
			Assert.Empty(k.Manager.Current.Layout);

			// Portal otvara i završava kao u daljinskom servisu.
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(k.Open(result.SessionId, [5]))).ResultCode);
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);
			var live = Read<RemoteServiceResult>(await k.Send(k.Result(result.SessionId, afterSequence: 0)));
			Assert.Equal("attempt-1", live.UnlockAttemptId);
			Assert.Equal([5], live.Openings.Select(o => o.DoorNumber));

			var end = await k.Send(k.End(result.SessionId));
			Assert.Equal(RemoteServiceEndModes.PortalConfirmed, Read<RemoteServiceResult>(end).EndMode);
			await WaitUntilAsync(() => k.C.Owner == null && k.M.State == S.Start);
			Assert.True(k.Journal.TryGet(result.SessionId, out var record));
			Assert.Equal(AgentCommands.ServiceUnlockResult, record.Command);
			var stored = Read<RemoteServiceResult>(await k.Send(k.Result(result.SessionId)));
			Assert.Equal(RemoteServiceKinds.LocalService, stored.Kind);
			Assert.Equal("attempt-1", stored.UnlockAttemptId);
		}

		[Fact]
		public async Task Local_service_does_not_start_twice_for_the_same_attempt()
		{
			var k = await StartKiosk();
			var first = Read<RemoteServiceResult>(await BeginLocal(k, attemptId: "attempt-5"));
			await k.Send(k.End(first.SessionId));
			await WaitUntilAsync(() => k.C.Owner == null && k.M.State == S.Start);

			Assert.Equal(AgentResultCodes.DuplicateConflict, (await BeginLocal(k, attemptId: "attempt-5")).ResultCode);
			Assert.Equal(S.Start, k.M.State);
		}

		/// <summary>
		/// Rok za početak (servisni ključ) se proverava pri ulasku u workflow (Codex, 27.12.2026): kad je Agent već dobio neuspeh,
		/// sesija ne počinje ni posle upisa dnevnika; dnevnik nosi isto odbijanje, kontroler se ne dira.
		/// </summary>
		[Fact]
		public async Task Local_service_does_not_enter_workflow_after_start_deadline()
		{
			int pauses = 0;
			var k = await StartKiosk(pauseDoorWatcher: () => { Interlocked.Increment(ref pauses); return Task.CompletedTask; });
			int commits = 0;

			var refused = await BeginLocal(k, attemptId: "attempt-7", tryCommitStart: () => { commits++; return false; });

			Assert.Equal(1, commits);
			Assert.Equal(AgentResultCodes.InternalError, refused.ResultCode);
			Assert.Equal(ServiceUnlockOutcome.StartTimeoutMessage, refused.Message);
			await WaitUntilAsync(() => k.C.Owner == null);
			// Odbijen početak se zatvara bez čitanja vrata: čitanje bi ponovo zaustavilo DoorWatcher posle oslobađanja rezervacije.
			Assert.Empty(k.Controller.CheckedModules);
			Assert.Equal(0, pauses);
			var asked = await k.Send(k.Result("attempt-7"));
			Assert.Equal(AgentResultCodes.InternalError, asked.ResultCode);
			Assert.Null(asked.Result);    // sesija koja nije počela nema rezultat za Agenta
			Assert.Equal(S.Start, k.M.State);
			Assert.Null(k.Manager.Current);
			Assert.Null(k.Status.Current.ActiveOperationId);
			Assert.True(k.Journal.TryGet("attempt-7", out var record));
			Assert.Equal(AgentResultCodes.InternalError, record.ResultCode);
			Assert.Empty(k.Controller.Opened);

			Assert.Equal(AgentResultCodes.Completed, (await BeginLocal(k, attemptId: "attempt-8", tryCommitStart: () => true)).ResultCode);
		}

		private sealed class ThrowingQuery : IAgentQueryHandler
		{
			public string Command => AgentCommands.GetCommandResult;
			public AgentCommandResult Handle(AgentRequest request) => throw new InvalidOperationException("test");
		}

		[Fact]
		public async Task Failed_read_is_NotReady_so_agent_asks_again()
		{
			var k = await StartKiosk();
			var dispatcher = new AgentCommandDispatcher([], logger: null, k.Time, queries: [new ThrowingQuery()]);

			var result = dispatcher.Dispatch(k.Result("bilo-koji"), __peer)!;

			// InternalError za sesiju znači trajno odbijen početak, pa greška pri čitanju mora biti privremena.
			Assert.Equal(AgentResultCodes.NotReady, result.ResultCode);
		}

		[Fact]
		public async Task Session_not_yet_accepted_by_workflow_has_no_result_for_agent()
		{
			var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var k = await StartKiosk(wrapHost: host => new GatedHost(host, held, gate.Task));

			var starting = BeginLocal(k, attemptId: "attempt-9");
			await held.Task.WaitAsync(__wait);
			var early = await k.Send(k.Result("attempt-9"));
			Assert.Equal(AgentResultCodes.InProgress, early.ResultCode);
			Assert.Null(early.Result);

			gate.SetResult();
			Assert.Equal(AgentResultCodes.Completed, (await starting).ResultCode);
			var live = await k.Send(k.Result("attempt-9"));
			Assert.Equal(AgentResultCodes.InProgress, live.ResultCode);
			Assert.Equal("attempt-9", Read<RemoteServiceResult>(live).UnlockAttemptId);
		}

		[Fact]
		public async Task Refused_start_without_written_end_is_OutcomeUnknown_after_restart()
		{
			AgentOperationJournal? journal = null;
			var k = await StartKiosk(wrapHost: host => new RefusingHost(host, beforeRefusal: () => journal!.FailWrite = _ => true));
			journal = k.Journal;
			var begin = k.Begin();

			Assert.Equal(AgentResultCodes.InternalError, (await k.Send(begin)).ResultCode);
			var refused = await k.Send(k.Result(begin.RequestId));
			Assert.Equal(AgentResultCodes.InternalError, refused.ResultCode);
			Assert.Null(refused.Result);

			// Restart: na disku je samo početni zapis (workflow ga nije potvrdio), pa sesija nije „počela i završena restartom".
			var restarted = await StartKiosk();
			var after = await restarted.Send(restarted.Result(begin.RequestId));
			Assert.Equal(AgentResultCodes.OutcomeUnknown, after.ResultCode);
			Assert.Null(after.Result);
		}

		[Fact]
		public async Task Opening_without_its_record_is_OutcomeUnknown_from_session_record_after_restart()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			k.Journal.FailWrite = r => r.Command == AgentCommands.OpenDoors;
			var open = k.Open(sessionId, [3]);
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(open)).ResultCode);
			await WaitUntilAsync(() => k.Controller.Opened.Contains(3) && k.Manager.Current?.IsOpening == false);
			await WaitUntilAsync(() => Read<RemoteServiceResult>(k.Manager.GetCommandResult(sessionId, null)).Openings.Count == 1);

			var restarted = await StartKiosk();
			// Oštećen rezultat druge sesije ne zaustavlja pretragu.
			await restarted.Journal.SaveAsync(new AgentOperationRecord {
				RequestId = "corrupt", Command = AgentCommands.BeginRemoteService, ResultCode = AgentResultCodes.Completed,
				Result = JsonSerializer.SerializeToElement(new { openings = "nije niz" }),
			});
			await restarted.Journal.SaveAsync(new AgentOperationRecord {
				RequestId = "corrupt-null", Command = AgentCommands.BeginRemoteService, ResultCode = AgentResultCodes.Completed,
				Result = JsonSerializer.SerializeToElement(new { openings = new object?[] { null } }),
			});
			await restarted.Journal.SaveAsync(new AgentOperationRecord {
				RequestId = "corrupt-none", Command = AgentCommands.BeginRemoteService, ResultCode = AgentResultCodes.Completed,
				Result = JsonSerializer.SerializeToElement(new { openings = (object?)null }),
			});
			var after = await restarted.Send(restarted.Result(open.RequestId));
			Assert.Equal(AgentResultCodes.ResultNotFound, (await restarted.Send(restarted.Result("nepoznat"))).ResultCode);

			Assert.Equal(AgentResultCodes.OutcomeUnknown, after.ResultCode);
			var result = Read<OpenDoorsResult>(after);
			Assert.Equal(sessionId, result.SessionId);
			Assert.False(result.Finished);
			Assert.Equal([(3, DoorOpenOutcomes.OpenConfirmed)], result.Openings.Select(o => (o.DoorNumber, o.Outcome)));
		}

		/// <summary>Host koji posle uspešnog ulaska u workflow izvrši <paramref name="after"/> pre povratka (npr. kvar diska, kraj sa ekrana).</summary>
		private sealed class AfterEntryHost(IRemoteServiceHost inner, Func<RemoteServiceSession, Task> after) : IRemoteServiceHost
		{
			public KioskLease? TryReserve(string source) => inner.TryReserve(source);
			public void Release(KioskLease lease) => inner.Release(lease);
			public async Task<bool> StartAsync(KioskLease lease, RemoteServiceSession session)
			{
				bool entered = await inner.StartAsync(lease, session).ConfigureAwait(false);
				await after(session).ConfigureAwait(false);
				return entered;
			}
			public void End(KioskLease lease) => inner.End(lease);
			public IReadOnlyList<int> GetUnavailableModules() => inner.GetUnavailableModules();
			public Task PauseDoorWatcherAsync() => inner.PauseDoorWatcherAsync();
		}

		[Fact]
		public async Task Start_whose_confirmation_is_not_written_is_refused_and_ends()
		{
			AgentOperationJournal? journal = null;
			var k = await StartKiosk(wrapHost: host => new AfterEntryHost(host, _ => { journal!.FailWrite = _ => true; return Task.CompletedTask; }));
			journal = k.Journal;
			var begin = k.Begin();

			// Prihvatanje nije na disku: posle pada bi zapis značio „nije potvrđena“, pa Agent ne dobija „počela“.
			var started = await k.Send(begin);
			Assert.Equal(AgentResultCodes.InternalError, started.ResultCode);
			await WaitUntilAsync(() => k.C.Owner == null && k.Manager.Current == null);
			Assert.Equal(S.Start, k.M.State);
			var asked = await k.Send(k.Result(begin.RequestId));
			Assert.Equal(AgentResultCodes.InternalError, asked.ResultCode);
			Assert.Null(asked.Result);

			journal.FailWrite = null;
			var restarted = await StartKiosk();
			Assert.Equal(AgentResultCodes.OutcomeUnknown, (await restarted.Send(restarted.Result(begin.RequestId))).ResultCode);
		}

		[Fact]
		public async Task Local_start_whose_confirmation_is_not_written_ends_without_reading_doors()
		{
			AgentOperationJournal? journal = null;
			var k = await StartKiosk(wrapHost: host => new AfterEntryHost(host, _ => { journal!.FailWrite = _ => true; return Task.CompletedTask; }));
			journal = k.Journal;

			Assert.Equal(AgentResultCodes.InternalError, (await BeginLocal(k, attemptId: "attempt-12")).ResultCode);
			await WaitUntilAsync(() => k.C.Owner == null && k.Manager.Current == null);
			Assert.Empty(k.Controller.CheckedModules);    // ništa nije otvarano pre potvrde, pa se ni ne čita
			Assert.Null((await k.Send(k.Result("attempt-12"))).Result);
			journal.FailWrite = null;
		}

		[Fact]
		public async Task Screen_end_before_confirmation_whose_end_is_not_written_did_not_start()
		{
			AgentOperationJournal? journal = null;
			var k = await StartKiosk(wrapHost: host => new AfterEntryHost(host, session => {
				journal!.FailWrite = _ => true;
				_ = session.EndFromScreenAsync();
				return Task.CompletedTask;
			}));
			journal = k.Journal;

			// Na disku je samo nepotvrđen početak (posle pada OutcomeUnknown), pa Agent ne sme da dobije „počela“.
			var started = await BeginLocal(k, attemptId: "attempt-13");
			Assert.Equal(AgentResultCodes.InternalError, started.ResultCode);
			await WaitUntilAsync(() => k.C.Owner == null && k.Manager.Current == null);
			var asked = await k.Send(k.Result("attempt-13"));
			Assert.Equal(AgentResultCodes.InternalError, asked.ResultCode);
			Assert.Null(asked.Result);
			Assert.Empty(k.Controller.CheckedModules);    // početak nije potvrđen, ništa nije otvarano, pa se vrata ne čitaju

			journal.FailWrite = null;
			var restarted = await StartKiosk();
			Assert.Equal(AgentResultCodes.OutcomeUnknown, (await restarted.Send(restarted.Result("attempt-13"))).ResultCode);
		}

		[Fact]
		public async Task Opening_whose_record_is_never_written_is_OutcomeUnknown_after_session_end()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			k.Journal.FailWrite = r => r.Command == AgentCommands.OpenDoors && r.ResultCode != AgentResultCodes.InProgress;
			var open = k.Open(sessionId, [3]);
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(open)).ResultCode);
			await WaitUntilAsync(() => k.Manager.Current?.IsOpening == false);

			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(sessionId))).ResultCode);

			// Isto kao posle restarta: završni zapis nije na disku, pa otvaranje nije „završeno“.
			var after = await k.Send(k.Result(open.RequestId));
			Assert.Equal(AgentResultCodes.OutcomeUnknown, after.ResultCode);
			Assert.False(Read<OpenDoorsResult>(after).Finished);
			k.Journal.FailWrite = null;
		}

		[Fact]
		public async Task Start_confirmed_by_an_earlier_save_is_not_refused_when_later_saves_fail()
		{
			AgentOperationJournal? journal = null;
			var k = await StartKiosk(wrapHost: host => new AfterEntryHost(host, async session => {
				// Prijava kodom upiše zapis bez oznake (potvrda je na disku), a tek posle toga disk otkaže.
				Assert.Equal(PresenceCodeResult.Accepted, await session.SubmitPresenceCodeAsync(__code));
				journal!.FailWrite = _ => true;
			}));
			journal = k.Journal;
			var begin = k.Begin();

			Assert.Equal(AgentResultCodes.Completed, (await k.Send(begin)).ResultCode);
			Assert.NotNull(k.Manager.Current);
			Assert.True(k.Manager.Current!.IsStartConfirmed);

			journal.FailWrite = null;
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(begin.RequestId))).ResultCode);
		}

		[Fact]
		public async Task Opening_record_whose_session_record_is_corrupt_is_still_answered()
		{
			var k = await StartKiosk();
			await k.Journal.SaveAsync(new AgentOperationRecord {
				RequestId = "s-corrupt", Command = AgentCommands.BeginRemoteService, ResultCode = AgentResultCodes.Completed,
				Result = JsonSerializer.SerializeToElement(new { sessionId = "s-corrupt", openings = new object?[] { null } }),
			});
			await k.Journal.SaveAsync(new AgentOperationRecord {
				RequestId = "o-1", Command = AgentCommands.OpenDoors, ResultCode = AgentResultCodes.OutcomeUnknown,
				Result = JsonSerializer.SerializeToElement(new OpenDoorsResult { SessionId = "s-corrupt", Finished = false }, AgentJson.Options),
			});

			var answer = await k.Send(k.Result("o-1"));

			Assert.Equal(AgentResultCodes.OutcomeUnknown, answer.ResultCode);
			Assert.Empty(Read<OpenDoorsResult>(answer).Openings);
			// I direktan upit za tu sesiju: konačan zapis, ne NotReady.
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.Result("s-corrupt"))).ResultCode);
		}

		[Fact]
		public async Task Unfinished_opening_reports_door_outcomes_as_on_disk_like_after_restart()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			// Disk otkaže posle upisa namere, a pre ishoda: kontroler potvrdi otvaranje samo u memoriji.
			k.Controller.BeforeOpen = _ => { k.Journal.FailWrite = _ => true; return Task.CompletedTask; };
			var open = k.Open(sessionId, [3]);
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(open)).ResultCode);
			await WaitUntilAsync(() => k.Manager.Current?.IsOpening == false);
			Assert.Equal(DoorOpenOutcomes.OpenConfirmed, k.Manager.Current!.LastOutcomeByDoor[3]);
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(sessionId))).ResultCode);

			var before = await k.Send(k.Result(open.RequestId));
			k.Journal.FailWrite = null;
			var restarted = await StartKiosk();
			var after = await restarted.Send(restarted.Result(open.RequestId));

			Assert.Equal(AgentResultCodes.OutcomeUnknown, before.ResultCode);
			Assert.Equal(after.ResultCode, before.ResultCode);
			Assert.Equal(Read<OpenDoorsResult>(after).Openings.Select(o => (o.DoorNumber, o.Outcome)),
						 Read<OpenDoorsResult>(before).Openings.Select(o => (o.DoorNumber, o.Outcome)));
			Assert.Equal([(3, DoorOpenOutcomes.OutcomeUnknown)], Read<OpenDoorsResult>(before).Openings.Select(o => (o.DoorNumber, o.Outcome)));
		}

		[Fact]
		public async Task Screen_end_before_the_owner_confirms_start_keeps_the_session_result()
		{
			var k = await StartKiosk(wrapHost: host => new AfterEntryHost(host, session => session.EndFromScreenAsync()));

			var started = await BeginLocal(k, attemptId: "attempt-11");
			Assert.Equal(AgentResultCodes.Completed, started.ResultCode);
			await WaitUntilAsync(() => k.Manager.Current == null);

			var asked = await k.Send(k.Result("attempt-11"));
			Assert.Equal(AgentResultCodes.Completed, asked.ResultCode);
			Assert.Equal(RemoteServiceEndModes.ScreenConfirmed, Read<RemoteServiceResult>(asked).EndMode);
			Assert.True(k.Journal.TryGet("attempt-11", out var record));
			Assert.False(record.StartPending);
		}

		[Fact]
		public async Task Agent_sees_last_saved_state_while_the_end_is_being_written()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			var holding = new ManualResetEventSlim();
			var release = new ManualResetEventSlim();
			k.Journal.FailWrite = r => {
				if (r.RequestId == sessionId && r.ResultCode != AgentResultCodes.InProgress) {
					holding.Set();
					release.Wait(__wait);
				}
				return false;
			};

			var ending = k.Send(k.End(sessionId));
			Assert.True(holding.Wait(__wait));
			var during = await k.Send(k.Result(sessionId));
			release.Set();

			Assert.Equal(AgentResultCodes.InProgress, during.ResultCode);
			Assert.Equal(RemoteServicePhases.Active, Read<RemoteServiceResult>(during).Phase);
			Assert.Equal(AgentResultCodes.Completed, (await ending).ResultCode);
			var after = await k.Send(k.Result(sessionId));
			Assert.Equal(AgentResultCodes.Completed, after.ResultCode);
			Assert.Equal(RemoteServicePhases.Ended, Read<RemoteServiceResult>(after).Phase);
		}

		[Fact]
		public async Task Opening_is_finished_for_agent_only_when_its_record_is_on_disk()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			k.Journal.FailWrite = r => r.Command == AgentCommands.OpenDoors && r.ResultCode == AgentResultCodes.Completed;
			var open = k.Open(sessionId, [3]);
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(open)).ResultCode);
			await WaitUntilAsync(() => k.Manager.Current?.IsOpening == false);

			var pending = await k.Send(k.Result(open.RequestId));
			Assert.Equal(AgentResultCodes.InProgress, pending.ResultCode);
			Assert.False(Read<OpenDoorsResult>(pending).Finished);

			k.Journal.FailWrite = null;    // ponavljanje upisa uspeva
			await WaitUntilAsync(() => k.Manager.GetCommandResult(open.RequestId, null).ResultCode == AgentResultCodes.Completed);
			var done = Read<OpenDoorsResult>(await k.Send(k.Result(open.RequestId)));
			Assert.True(done.Finished);
			Assert.Equal([(3, DoorOpenOutcomes.OpenConfirmed)], done.Openings.Select(o => (o.DoorNumber, o.Outcome)));
		}

		[Fact]
		public async Task Local_service_keeps_valid_layout_and_drops_invalid_one()
		{
			var k = await StartKiosk();
			var layout = Layout(16);
			layout.Add(new LayoutBox { DoorNumber = 30, Size = BoxSizes.S, Column = 3, Row = 1 });

			var withLayout = Read<RemoteServiceResult>(await BeginLocal(k, layout));
			Assert.Equal(16, k.Manager.Current!.Layout.Count);
			Assert.Equal([30], withLayout.IgnoredDoors);
			await k.Send(k.End(withLayout.SessionId));
			await WaitUntilAsync(() => k.C.Owner == null && k.M.State == S.Start);

			// Dvaput ista vrata: raspored nije ispravan, sesija ipak počinje, sa unosom broja vrata.
			List<LayoutBox> invalid = [new() { DoorNumber = 1, Size = BoxSizes.S, Column = 1, Row = 1 }, new() { DoorNumber = 1, Size = BoxSizes.S, Column = 1, Row = 2 }];
			var started = await BeginLocal(k, invalid);
			Assert.Equal(AgentResultCodes.Completed, started.ResultCode);
			Assert.Empty(k.Manager.Current!.Layout);
			Assert.Empty(Read<RemoteServiceResult>(started).IgnoredDoors);
		}

		[Fact]
		public async Task Local_service_is_busy_while_another_session_runs_and_idle_is_clamped()
		{
			var k = await StartKiosk();
			await k.BeginActive();

			Assert.Equal(AgentResultCodes.Busy, (await BeginLocal(k)).ResultCode);

			var k2 = await StartKiosk();
			Assert.Equal(AgentResultCodes.Completed, (await BeginLocal(k2, idle: 5)).ResultCode);
			Assert.Equal(TimeSpan.FromSeconds(RemoteServiceLimits.MinIdleTimeoutSeconds), k2.Manager.Current!.IdleDeadline - k2.Time.Now);
		}

		/// <summary>
		/// Sesija na ključ je aktivna od početka: dok workflow ne prihvati početak, portal ne otvara (Codex 26.12.2026). Odbijen
		/// početak ne dira kontroler.
		/// </summary>
		[Fact]
		public async Task Local_service_portal_cannot_open_before_workflow_accepts_it()
		{
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var k = await StartKiosk(wrapHost: host => new GatedHost(new RefusingHost(host), held, gate.Task));

			var begin = k.Manager.BeginLocalService("attempt-2", layout: null, 600);
			await held.Task.WaitAsync(__wait);
			var sessionId = k.Status.Current.ActiveOperationId!;
			Assert.Equal(AgentResultCodes.NotReady, (await k.Send(k.Open(sessionId, [5]))).ResultCode);
			gate.TrySetResult();

			Assert.Equal(AgentResultCodes.Busy, (await begin.Pending!.WaitAsync(__wait)).ResultCode);
			Assert.Empty(k.Controller.Opened);
		}

		[Fact]
		public async Task Local_service_interrupted_by_restart_is_closed_on_next_start()
		{
			var k = await StartKiosk();
			var sessionId = Read<RemoteServiceResult>(await BeginLocal(k, attemptId: "attempt-9")).SessionId;

			var reloaded = new AgentOperationJournal(JournalFolder, logger: null, k.Time);
			reloaded.Initialize(RemoteServiceManager.Recoverers);

			Assert.True(reloaded.TryGet(sessionId, out var record));
			var recovered = record.Result!.Value.Deserialize<RemoteServiceResult>(AgentJson.Options)!;
			Assert.Equal(RemoteServiceEndModes.ProcessRestart, recovered.EndMode);
			Assert.Equal(RemoteServiceKinds.LocalService, recovered.Kind);
			Assert.Equal("attempt-9", recovered.UnlockAttemptId);
		}

		[Fact]
		public async Task Courier_assist_enters_the_session_as_Agent_with_its_activity_and_kind_in_every_result()
		{
			var k = await StartKiosk();
			var begin = k.Courier();

			var started = await k.Send(begin);

			Assert.Equal(AgentResultCodes.Completed, started.ResultCode);
			Assert.Contains("Pomoć kuriru je počela", started.Message);
			Assert.Equal(RemoteServiceKinds.CourierAssist, Read<RemoteServiceResult>(started).Kind);
			Assert.Equal(S.RemoteService, k.M.State);
			Assert.Equal(WorkflowStatusRules.AgentRole, k.Status.Current.Role);
			Assert.Equal(RemoteServiceKinds.CourierAssist, k.Status.Current.Activity);
			Assert.Equal(begin.RequestId, k.Status.Current.ActiveOperationId);
			Assert.True(k.Manager.Current!.IsCourierAssist);
			Assert.Empty(k.Manager.Current.Layout);

			Assert.Equal(PresenceCodeResult.Accepted, await k.Manager.Current.SubmitPresenceCodeAsync(__code));
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(k.Open(begin.RequestId, [5]))).ResultCode);
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);

			var live = await k.Send(k.Result(begin.RequestId, afterSequence: 1));
			Assert.Equal(RemoteServiceKinds.CourierAssist, Read<RemoteServiceResult>(live).Kind);
			Assert.Equal([5], Read<RemoteServiceResult>(live).Openings.Select(o => o.DoorNumber));

			var end = await k.Send(k.End(begin.RequestId));
			Assert.Equal(RemoteServiceKinds.CourierAssist, Read<RemoteServiceResult>(end).Kind);
			Assert.Contains("Pomoć kuriru je završena", end.Message);
			await WaitUntilAsync(() => k.C.Owner == null && k.M.State == S.Start);

			var stored = await k.Send(k.Result(begin.RequestId, afterSequence: 5));
			Assert.Equal(RemoteServiceKinds.CourierAssist, Read<RemoteServiceResult>(stored).Kind);
			Assert.Equal(RemoteServiceKinds.CourierAssist, Read<RemoteServiceResult>(await k.Send(k.End(begin.RequestId))).Kind);
		}

		[Theory]
		[InlineData(59, __code)]
		[InlineData(1801, __code)]
		[InlineData(300, "12345")]
		[InlineData(300, "1234567")]
		[InlineData(300, "12a456")]
		[InlineData(300, null)]
		public async Task Courier_assist_with_invalid_idle_timeout_or_code_is_InvalidRequest(int idle, string? code)
		{
			var k = await StartKiosk();
			var payload = new JsonObject { ["idleTimeoutSeconds"] = idle, ["presenceCode"] = code };

			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Request(AgentCommands.BeginCourierAssist, payload))).ResultCode);
			Assert.Null(k.C.Owner);
			Assert.Equal(S.Start, k.M.State);
		}

		[Theory]
		[InlineData(60)]
		[InlineData(1800)]
		public async Task Courier_assist_accepts_the_same_idle_range_as_the_service_session(int idle)
		{
			var k = await StartKiosk();

			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.Courier(idle: idle))).ResultCode);
		}

		[Fact]
		public async Task Courier_assist_opens_exactly_one_door_from_the_portal()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive(courier: true);

			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(sessionId, all: true))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(sessionId, [5, 6]))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(sessionId, [5, 5]))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidDoor, (await k.Send(k.Open(sessionId, [17]))).ResultCode);
			Assert.Empty(k.Controller.Opened);

			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(k.Open(sessionId, [16]))).ResultCode);
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);
			Assert.Equal([16], k.Controller.Opened);
		}

		/// <summary>
		/// Pomoć kuriru ne otvara servisna vrata (CourierAssist.md, izmena 22.12.2026): ServiceDoorNotAllowed, bez otvaranja i
		/// zapisa; oblik zahteva se proverava prvo, a pravilo važi i pre prijave. Servisna sesija ih otvara.
		/// </summary>
		[Fact]
		public async Task Courier_assist_does_not_open_the_service_door()
		{
			var k = await StartKiosk(serviceDoorNumber: 7);
			var courier = k.Courier();
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(courier)).ResultCode);

			Assert.Equal(AgentResultCodes.ServiceDoorNotAllowed, (await k.Send(k.Open(courier.RequestId, [7]))).ResultCode);
			Assert.Equal(PresenceCodeResult.Accepted, await k.Manager.Current!.SubmitPresenceCodeAsync(__code));
			var open = k.Open(courier.RequestId, [7]);
			var rejected = await k.Send(open);
			Assert.Equal(AgentResultCodes.ServiceDoorNotAllowed, rejected.ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(courier.RequestId, [7, 7]))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(courier.RequestId, [7, 8]))).ResultCode);
			Assert.False(k.Journal.TryGet(open.RequestId, out _));
			Assert.Empty(Read<RemoteServiceResult>(k.Manager.GetCommandResult(courier.RequestId, afterSequence: null)).Openings);
			Assert.Empty(k.Controller.Opened);

			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(courier.RequestId))).ResultCode);
			await WaitUntilAsync(() => k.Manager.Current == null && k.C.Owner == null);
			Assert.Equal(AgentResultCodes.ServiceDoorNotAllowed, (await k.Send(k.Open(courier.RequestId, [7]))).ResultCode);

			var sessionId = await k.BeginActive();
			Assert.Equal(AgentResultCodes.InProgress, (await k.Send(k.Open(sessionId, [7]))).ResultCode);
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);
			Assert.Equal([7], k.Controller.Opened);
		}

		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public async Task Service_session_and_courier_assist_compete_for_the_kiosk_first_one_wins(bool courierFirst)
		{
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var k = await StartKiosk(wrapHost: host => new GatedHost(host, held, gate.Task));
			var first = courierFirst ? k.Courier() : k.Begin();
			var second = courierFirst ? k.Begin() : k.Courier();

			// Prvi zahtev se drži pred ulaskom u workflow (rezervacija je njegova) dok drugi ne dobije odgovor.
			var firstResult = k.Dispatcher.Dispatch(first, __peer)!;
			await held.Task.WaitAsync(__wait);
			var secondResult = k.Dispatcher.Dispatch(second, __peer)!;
			Assert.Equal(AgentResultCodes.Busy, secondResult.Pending is { } pending ? (await pending.WaitAsync(__wait)).ResultCode : secondResult.ResultCode);
			Assert.False(firstResult.Pending!.IsCompleted);
			gate.SetResult();

			Assert.Equal(AgentResultCodes.Completed, (await firstResult.Pending!.WaitAsync(__wait)).ResultCode);
			Assert.Equal(first.RequestId, k.Manager.Current!.SessionId);
			Assert.Equal(courierFirst, k.Manager.Current.IsCourierAssist);
		}

		/// <summary>
		/// Host koji ne uvodi sesiju u workflow (kiosk je u međuvremenu zauzet): rezervacija se oslobađa.
		/// <paramref name="beforeRefusal"/>: zove se pre odbijanja (npr. kvar dnevnika).
		/// </summary>
		private sealed class RefusingHost(IRemoteServiceHost inner, Action? beforeRefusal = null) : IRemoteServiceHost
		{
			public KioskLease? TryReserve(string source) => inner.TryReserve(source);
			public void Release(KioskLease lease) => inner.Release(lease);
			public Task<bool> StartAsync(KioskLease lease, RemoteServiceSession session)
			{
				beforeRefusal?.Invoke();
				inner.Release(lease);
				return Task.FromResult(false);
			}
			public void End(KioskLease lease) => inner.End(lease);
			public IReadOnlyList<int> GetUnavailableModules() => inner.GetUnavailableModules();
			public Task PauseDoorWatcherAsync() => inner.PauseDoorWatcherAsync();
		}

		/// <summary>Host koji ulazak u workflow drži dok se <paramref name="gate"/> ne završi; <paramref name="held"/> javlja da čeka.</summary>
		private sealed class GatedHost(IRemoteServiceHost inner, TaskCompletionSource held, Task gate) : IRemoteServiceHost
		{
			public KioskLease? TryReserve(string source) => inner.TryReserve(source);
			public void Release(KioskLease lease) => inner.Release(lease);
			public async Task<bool> StartAsync(KioskLease lease, RemoteServiceSession session)
			{
				held.TrySetResult();
				await gate.ConfigureAwait(false);
				return await inner.StartAsync(lease, session).ConfigureAwait(false);
			}
			public void End(KioskLease lease) => inner.End(lease);
			public IReadOnlyList<int> GetUnavailableModules() => inner.GetUnavailableModules();
			public Task PauseDoorWatcherAsync() => inner.PauseDoorWatcherAsync();
		}

		/// <summary>
		/// Početak koji nije ušao u workflow je Busy i za ponovljen zahtev i za GetCommandResult, ne „već je počela" (Codex
		/// 22.12.2026: zapis kraja PortalCancelled je bio Completed).
		/// </summary>
		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public async Task Start_refused_by_workflow_stays_Busy_for_repeats(bool courier)
		{
			var k = await StartKiosk(wrapHost: host => new RefusingHost(host), serviceDoorNumber: 7);
			var begin = courier ? k.Courier() : k.Begin();
			// Ishod iz dnevnika pri svakoj promeni statusa (i u trenutku kad status objavi kraj operacije): nikad Completed.
			var seen = new ConcurrentQueue<string>();
			using var subscription = k.Status.Subscribe(_ => {
				if (k.Journal.TryGet(begin.RequestId, out var record)) {
					seen.Enqueue(record.ResultCode);
				}
			});

			Assert.Equal(AgentResultCodes.Busy, (await k.Send(begin)).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await k.Send(begin)).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await k.Send(k.Result(begin.RequestId))).ResultCode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.End(begin.RequestId))).ResultCode);
			await WaitUntilAsync(() => k.C.Owner == null && k.Manager.Current == null);
			// Odbijen početak nije bio sesija: ni pravila pomoći kuriru (servisna vrata, oblik) ne važe, kao i za kraj.
			var open = k.Open(begin.RequestId, [7]);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(open)).ResultCode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.Open(begin.RequestId, [5, 6]))).ResultCode);
			Assert.False(k.Journal.TryGet(open.RequestId, out _));
			Assert.Empty(k.Controller.Opened);
			Assert.Equal(S.Start, k.M.State);
			Assert.NotEmpty(seen);
			Assert.All(seen, code => Assert.Contains(code, new[] { AgentResultCodes.InProgress, AgentResultCodes.Busy }));

			// Posle restarta dnevnik vraća isto odbijanje.
			var reloaded = new AgentOperationJournal(JournalFolder, logger: null, k.Time);
			reloaded.Initialize(RemoteServiceManager.Recoverers);
			Assert.True(reloaded.TryGet(begin.RequestId, out var stored));
			Assert.Equal(AgentResultCodes.Busy, stored.ResultCode);
		}

		/// <summary>
		/// Isti zahtev ponovljen dok odbijen početak još traje dobija ishod originala (Busy), ne „već je počela" (Codex 22.12.2026).
		/// </summary>
		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public async Task Repeated_begin_while_refused_start_is_pending_gets_Busy(bool courier)
		{
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var k = await StartKiosk(wrapHost: host => new GatedHost(new RefusingHost(host), held, gate.Task));
			var begin = courier ? k.Courier() : k.Begin();

			var original = k.Dispatcher.Dispatch(begin, __peer)!;
			await held.Task.WaitAsync(__wait);
			var repeated = k.Dispatcher.Dispatch(begin, __peer)!;
			gate.SetResult();

			Assert.Equal(AgentResultCodes.Busy, (await original.Pending!.WaitAsync(__wait)).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, repeated.Pending is { } pending ? (await pending.WaitAsync(__wait)).ResultCode : repeated.ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await k.Send(begin)).ResultCode);
		}

		/// <summary>Odbijen početak čiji kraj nije upisan na disk: InternalError kao kad dnevnik nije dostupan na početku.</summary>
		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public async Task Refused_start_whose_end_is_not_written_is_InternalError(bool courier)
		{
			var k = await StartKiosk(wrapHost: host => new RefusingHost(host, beforeRefusal: () => Directory.Delete(JournalFolder, recursive: true)));
			var begin = courier ? k.Courier() : k.Begin();
			// Ishod u trenutku kad status objavi kraj (operacija sklonjena iz statusa) već je konačan InternalError, ne Busy.
			var atEnd = new ConcurrentQueue<string>();
			using var subscription = k.Status.Subscribe(snapshot => {
				if (snapshot.ActiveOperationId == null && k.Journal.TryGet(begin.RequestId, out var record)) {
					atEnd.Enqueue(record.ResultCode);
				}
			});

			Assert.Equal(AgentResultCodes.InternalError, (await k.Send(begin)).ResultCode);
			Assert.NotEmpty(atEnd);
			Assert.All(atEnd, code => Assert.Equal(AgentResultCodes.InternalError, code));
			Assert.Equal(AgentResultCodes.InternalError, (await k.Send(begin)).ResultCode);
			Assert.Equal(AgentResultCodes.InternalError, (await k.Send(k.Result(begin.RequestId))).ResultCode);
			await WaitUntilAsync(() => k.C.Owner == null && k.Manager.Current == null);
			Assert.Equal(S.Start, k.M.State);
		}

		[Fact]
		public async Task Repeated_courier_assist_returns_the_same_session_and_the_id_conflicts_with_the_other_start_command()
		{
			var k = await StartKiosk();
			var begin = k.Courier();
			await k.Send(begin);

			var repeated = await k.Send(begin);
			Assert.Equal(AgentResultCodes.Completed, repeated.ResultCode);
			Assert.Equal(begin.RequestId, Read<RemoteServiceResult>(repeated).SessionId);
			Assert.Contains("Pomoć kuriru je već počela", repeated.Message);

			Assert.Equal(AgentResultCodes.DuplicateConflict, (await k.Send(k.Courier(code: "654321", requestId: begin.RequestId))).ResultCode);
			Assert.Equal(AgentResultCodes.DuplicateConflict, (await k.Send(k.Begin(requestId: begin.RequestId))).ResultCode);
			Assert.Equal(begin.RequestId, k.Manager.Current!.SessionId);
		}

		[Fact]
		public async Task Service_session_id_conflicts_with_courier_assist()
		{
			var k = await StartKiosk();
			var begin = k.Begin();
			await k.Send(begin);

			Assert.Equal(AgentResultCodes.DuplicateConflict, (await k.Send(k.Courier(requestId: begin.RequestId))).ResultCode);
			Assert.False(k.Manager.Current!.IsCourierAssist);
		}

		[Fact]
		public async Task Shutdown_and_other_starts_are_refused_during_courier_assist()
		{
			var k = await StartKiosk();
			await k.BeginActive(courier: true);

			Assert.Equal(AgentResultCodes.Busy, (await k.Send(k.Shutdown())).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await k.Send(k.Begin())).ResultCode);
			Assert.Equal(AgentResultCodes.Busy, (await k.Send(k.Courier())).ResultCode);
			Assert.Equal(0, k.ShutdownRequests);
		}

		[Theory]
		[InlineData(AgentCommands.BeginRemoteService, RemoteServiceKinds.RemoteService)]
		[InlineData(AgentCommands.BeginCourierAssist, RemoteServiceKinds.CourierAssist)]
		public async Task Stored_session_without_kind_gets_it_from_its_start_command(string command, string kind)
		{
			var k = await StartKiosk();
			// Zapis izdanja pre polja Kind: JSON bez svojstva kind.
			var stored = JsonDocument.Parse("""{"sessionId":"stara","phase":"Ended","endMode":"PortalConfirmed","lastSequence":1}""").RootElement.Clone();
			Assert.True(await k.Journal.SaveAsync(new AgentOperationRecord {
				RequestId = "stara", Command = command, ResultCode = AgentResultCodes.Completed, Result = stored, CreatedUtc = k.Time.Now,
			}));

			Assert.Equal(kind, Read<RemoteServiceResult>(await k.Send(k.Result("stara"))).Kind);
			Assert.Equal(kind, Read<RemoteServiceResult>(await k.Send(k.End("stara"))).Kind);
		}

		// ─── OpenDoors ─────────────────────────────────────────────────────────────

		[Fact]
		public async Task OpenDoors_before_login_unknown_session_and_bad_door_are_refused()
		{
			var k = await StartKiosk();
			var begin = k.Begin();
			await k.Send(begin);

			Assert.Equal(AgentResultCodes.TechnicianNotPresent, (await k.Send(k.Open(begin.RequestId, [1]))).ResultCode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.Open("nepoznata", [1]))).ResultCode);
			await k.Manager.Current!.SubmitPresenceCodeAsync(__code);
			Assert.Equal(AgentResultCodes.InvalidDoor, (await k.Send(k.Open(begin.RequestId, [17]))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(begin.RequestId, [1], all: true))).ResultCode);
			Assert.Empty(k.Controller.Opened);
		}

		/// <summary>
		/// Završena pomoć kuriru: nedozvoljen oblik otvaranja je i dalje InvalidRequest (CourierAssist.md), ispravan
		/// NoServiceSession; posle servisne sesije oblik se ne proverava (Codex 22.12.2026).
		/// </summary>
		[Fact]
		public async Task OpenDoors_after_courier_assist_ended_still_checks_the_request_shape()
		{
			var k = await StartKiosk();
			var courier = k.Courier();
			await k.Send(courier);
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(courier.RequestId))).ResultCode);
			await WaitUntilAsync(() => k.Manager.Current == null && k.C.Owner == null);

			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(courier.RequestId, [5, 5]))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(courier.RequestId, [5, 6]))).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, (await k.Send(k.Open(courier.RequestId, all: true))).ResultCode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.Open(courier.RequestId, [5]))).ResultCode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.Open(k.Begin().RequestId, all: true))).ResultCode);

			var service = k.Begin();
			await k.Send(service);
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(service.RequestId))).ResultCode);
			await WaitUntilAsync(() => k.Manager.Current == null && k.C.Owner == null);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.Open(service.RequestId, [5, 5]))).ResultCode);
			Assert.Empty(k.Controller.Opened);
		}

		[Fact]
		public async Task OpenDoors_is_InProgress_and_outcome_comes_through_GetCommandResult()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			var open = k.Open(sessionId, [1, 2]);

			var accepted = await k.Send(open);

			Assert.Equal(AgentResultCodes.InProgress, accepted.ResultCode);
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);
			var result = await k.Send(k.Result(open.RequestId));
			Assert.Equal(AgentResultCodes.Completed, result.ResultCode);
			var openings = Read<OpenDoorsResult>(result);
			Assert.True(openings.Finished);
			Assert.Equal([1, 2], openings.Openings.Select(o => o.DoorNumber));
			Assert.All(openings.Openings, o => Assert.Equal(DoorOpenSources.Portal, o.Source));

			var session = await k.Send(k.Result(sessionId));
			Assert.Equal(AgentResultCodes.InProgress, session.ResultCode);
			Assert.Equal(2, Read<RemoteServiceResult>(session).Openings.Count);
			Assert.Equal(Read<RemoteServiceResult>(session).LastSequence, k.Status.Current.OperationSequence);

			var later = await k.Send(k.Result(sessionId, afterSequence: openings.Openings[0].Sequence));
			Assert.Equal([2], Read<RemoteServiceResult>(later).Openings.Select(o => o.DoorNumber));
		}

		[Fact]
		public async Task Repeated_OpenDoors_does_not_open_again()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			var open = k.Open(sessionId, [3]);
			await k.Send(open);
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);

			var repeated = await k.Send(open);

			Assert.Equal(AgentResultCodes.Completed, repeated.ResultCode);
			Assert.Equal([3], k.Controller.Opened);
			var conflict = k.Open(sessionId, [4], requestId: open.RequestId);
			Assert.Equal(AgentResultCodes.DuplicateConflict, (await k.Send(conflict)).ResultCode);
		}

		// ─── EndRemoteService, gašenje i rezultat ──────────────────────────────────

		[Fact]
		public async Task End_returns_session_result_frees_the_kiosk_and_repeats_safely()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			await k.Send(k.Open(sessionId, [1]));
			await WaitUntilAsync(() => !k.Manager.Current!.IsOpening);

			var end = await k.Send(k.End(sessionId));

			Assert.Equal(AgentResultCodes.Completed, end.ResultCode);
			var result = Read<RemoteServiceResult>(end);
			Assert.Equal(RemoteServicePhases.Ended, result.Phase);
			Assert.Equal(RemoteServiceEndModes.PortalConfirmed, result.EndMode);
			Assert.Equal([1, 2], k.Controller.CheckedModules);
			await WaitUntilAsync(() => k.C.Owner == null);
			Assert.Equal(S.Start, k.M.State);
			Assert.Null(k.Status.Current.ActiveOperationId);
			Assert.False(k.Status.Current.Busy);
			Assert.Null(k.Manager.Current);

			var again = await k.Send(k.End(sessionId));
			Assert.Equal(AgentResultCodes.Completed, again.ResultCode);
			Assert.Equal(RemoteServiceEndModes.PortalConfirmed, Read<RemoteServiceResult>(again).EndMode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.Open(sessionId, [2]))).ResultCode);
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.Result(sessionId))).ResultCode);
			Assert.Equal(AgentResultCodes.NoServiceSession, (await k.Send(k.End("nepoznata"))).ResultCode);
		}

		[Fact]
		public async Task End_before_login_is_PortalCancelled()
		{
			var k = await StartKiosk();
			var begin = k.Begin();
			await k.Send(begin);

			var end = await k.Send(k.End(begin.RequestId));

			Assert.Equal(RemoteServiceEndModes.PortalCancelled, Read<RemoteServiceResult>(end).EndMode);
			Assert.Empty(k.Controller.CheckedModules);
		}

		[Fact]
		public async Task End_while_Begin_is_starting_waits_for_the_start_and_frees_the_kiosk()
		{
			// Početak stoji na prikazu stranice; kraj iz portala („Odustani") stiže pre odgovora na Begin.
			var showing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var k = await StartKiosk(showSession: async _ => {
				showing.TrySetResult();
				await gate.Task;
			});
			var begin = k.Begin();
			var beginPending = k.Dispatcher.Dispatch(begin, __peer)!.Pending!;
			await showing.Task.WaitAsync(__wait);

			var endPending = k.Dispatcher.Dispatch(k.End(begin.RequestId), __peer)!.Pending!;
			await Task.Delay(200);
			Assert.False(endPending.IsCompleted, "kraj ne sme da prođe dok početak nije završen");
			gate.SetResult();

			Assert.Equal(AgentResultCodes.Completed, (await beginPending.WaitAsync(__wait)).ResultCode);
			var end = await endPending.WaitAsync(__wait);
			Assert.Equal(AgentResultCodes.Completed, end.ResultCode);
			Assert.Equal(RemoteServiceEndModes.PortalCancelled, Read<RemoteServiceResult>(end).EndMode);
			await WaitUntilAsync(() => k.C.Owner == null);
			Assert.Equal(S.Start, k.M.State);
			Assert.Null(k.Manager.Current);
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.Begin())).ResultCode);
		}

		[Fact]
		public async Task Shutdown_and_local_inputs_are_refused_during_session()
		{
			var k = await StartKiosk();
			await k.BeginActive();

			Assert.Equal(AgentResultCodes.Busy, (await k.Send(k.Shutdown())).ResultCode);
			Assert.Equal(0, k.ShutdownRequests);
			Assert.Null(k.C.TryBegin(k.M, KioskLeaseMode.WorkflowSession, "Client", "test"));
			Assert.Equal(AgentResultCodes.Busy, (await k.Send(k.Begin())).ResultCode);
		}

		/// <summary>
		/// <c>RequestId</c> važi za sve komande (Codex v4 F1, 26.11.2026): ID završene servisne sesije za drugu komandu je
		/// <see cref="AgentResultCodes.DuplicateConflict"/>. Ranije je dispatcher tražio ID samo u izvoru te komande, pa je
		/// <c>ShutdownApplication</c> (pamti se u memoriji) prošao i zakazao gašenje.
		/// </summary>
		[Fact]
		public async Task Request_id_of_a_finished_session_is_a_conflict_for_another_command()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(k.End(sessionId))).ResultCode);
			await WaitUntilAsync(() => k.C.Owner == null && k.M.State == S.Start);

			var shutdown = await k.Send(k.Shutdown(sessionId));

			Assert.Equal(AgentResultCodes.DuplicateConflict, shutdown.ResultCode);
			Assert.Null(shutdown.AfterResponse);
			Assert.Equal(0, k.ShutdownRequests);
			Assert.Equal(KioskLifecycles.Ready, k.Status.Current.Lifecycle);
		}

		/// <summary>Obrnuto: ID prihvaćenog <c>ShutdownApplication</c> (memorija) za komandu koja se pamti u dnevniku.</summary>
		[Fact]
		public async Task Request_id_of_an_accepted_shutdown_is_a_conflict_for_Begin()
		{
			var k = await StartKiosk();
			var shutdown = k.Shutdown();
			Assert.Equal(AgentResultCodes.Completed, (await k.Send(shutdown)).ResultCode);

			Assert.Equal(AgentResultCodes.DuplicateConflict, (await k.Send(k.Begin(requestId: shutdown.RequestId))).ResultCode);
		}

		/// <summary>
		/// JSON <c>null</c> u payload-u (Codex v4 F1, 26.11.2026): ugovoren odgovor umesto izuzetka iz <c>Dispatch</c> — kod
		/// prisustva → <see cref="AgentResultCodes.InvalidRequest"/>, stavka rasporeda → <see cref="AgentResultCodes.InvalidDoor"/>.
		/// </summary>
		[Theory]
		[InlineData("presenceCode", AgentResultCodes.InvalidRequest)]
		[InlineData("layout[]", AgentResultCodes.InvalidDoor)]
		public async Task Begin_with_explicit_json_null_is_rejected_by_contract(string nulled, string expected)
		{
			var k = await StartKiosk();
			var payload = JsonNode.Parse(k.Begin().Payload!.Value.GetRawText())!.AsObject();
			if (nulled == "layout[]") {
				payload["layout"]!.AsArray().Add(null);
			}
			else {
				payload[nulled] = null;
			}

			var result = await k.Send(k.Request(AgentCommands.BeginRemoteService, payload));

			Assert.Equal(expected, result.ResultCode);
			Assert.Null(k.C.Owner);
			Assert.Equal(S.Start, k.M.State);
		}

		[Fact]
		public async Task GetCommandResult_for_unknown_id_is_ResultNotFound()
		{
			var k = await StartKiosk();

			Assert.Equal(AgentResultCodes.ResultNotFound, (await k.Send(k.Result("nepoznat"))).ResultCode);
		}

		[Fact]
		public async Task Session_interrupted_by_restart_is_ProcessRestart_and_kiosk_accepts_a_new_one()
		{
			var k = await StartKiosk();
			var sessionId = await k.BeginActive();

			var restarted = await StartKiosk();     // nov proces nad istim dnevnikom
			var result = await restarted.Send(restarted.Result(sessionId));

			Assert.Equal(AgentResultCodes.Completed, result.ResultCode);
			Assert.Equal(RemoteServiceEndModes.ProcessRestart, Read<RemoteServiceResult>(result).EndMode);
			Assert.Equal(AgentResultCodes.Completed, (await restarted.Send(restarted.End(sessionId))).ResultCode);
			Assert.Equal(AgentResultCodes.Completed, (await restarted.Send(restarted.Begin())).ResultCode);
		}

		// ─── Preko pravog pipe-a ───────────────────────────────────────────────────

		[Fact]
		public async Task Over_the_pipe_session_survives_disconnect_and_result_is_read_without_instance()
		{
			var k = await StartKiosk();
			await using var server = StartServer(k);
			var begin = k.Begin();

			await using (var first = await TestAgentClient.ConnectAsync(server.PipeName)) {
				var hello = await first.HandshakeAsync();
				Assert.Contains(AgentCommands.BeginRemoteService, hello.SupportedCommands);
				Assert.Contains(AgentCommands.OpenDoors, hello.SupportedCommands);
				Assert.Contains(AgentCommands.EndRemoteService, hello.SupportedCommands);
				Assert.Contains(AgentCommands.GetCommandResult, hello.SupportedCommands);
				var response = await first.RequestAsync(begin);
				Assert.Equal(AgentResultCodes.Completed, response.ResultCode);
				Assert.Equal(RemoteServicePhases.AwaitingTechnician, AgentJson.ReadResult<RemoteServiceResult>(response)!.Phase);
			}
			await k.Manager.Current!.SubmitPresenceCodeAsync(__code);

			await using var second = await TestAgentClient.ConnectAsync(server.PipeName);
			await second.HandshakeAsync();
			var progress = await second.RequestAsync(k.Result(begin.RequestId));
			Assert.Equal(AgentResultCodes.InProgress, progress.ResultCode);
			Assert.Equal(RemoteServicePhases.Active, AgentJson.ReadResult<RemoteServiceResult>(progress)!.Phase);

			var end = await second.RequestAsync(k.End(begin.RequestId));
			Assert.Equal(AgentResultCodes.Completed, end.ResultCode);
			Assert.Equal(RemoteServiceEndModes.PortalConfirmed, AgentJson.ReadResult<RemoteServiceResult>(end)!.EndMode);
		}

		private sealed class TestServer(AgentPipeServer server, string pipeName) : IAsyncDisposable
		{
			public string PipeName { get; } = pipeName;

			public ValueTask DisposeAsync() => server.DisposeAsync();
		}

		private static TestServer StartServer(Kiosk k)
		{
			// v4: ime pipe-a (Windows) ili putanja Unix socket-a (Linux); dozvoljen klijent je tekući korisnik.
			var pipeName = TestAgentClient.NewAddress();
			var options = new AgentPipeServerOptions {
				PipeName = pipeName,
				SocketPath = pipeName,
				AllowCurrentUser = true,
				HeartbeatInterval = TimeSpan.FromSeconds(30),
				ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
			};
			var server = new AgentPipeServer(options, k.Status, _ => Task.FromResult(true), logger: null, k.Dispatcher);
			Assert.True(server.Start());
			return new TestServer(server, pipeName);
		}
	}
}
