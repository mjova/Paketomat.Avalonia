using System.Collections.Concurrent;
using System.Text.Json;
using Flatsoft.Common;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.AgentCommunication;
using TopPos.Kiosk.ViewModels;
using TopPos.Kiosk.Workflow;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>
	/// Servisni ključ (ugovor ServiceUnlock.md, 25.12.2026): stanje Agenta po vezi, jedan otvoren pokušaj sa rokom, ishod samo
	/// jednom i samo sa iste veze, kanal (Hello, pretplata, događaj) i ekran „Status uređaja“. Početak sesije
	/// <see cref="RemoteServiceKinds.LocalService"/> pokriva <see cref="RemoteServiceCommandsTests"/>.
	/// </summary>
	public class ServiceUnlockTests
	{
		private static readonly TimeSpan __wait = TimeSpan.FromSeconds(5);
		private const string __key = "12345678";

		private sealed class Agent
		{
			public ConcurrentQueue<ServiceUnlockAttemptPayload> Sent { get; } = new();

			public bool Accept { get; set; } = true;

			public bool Send(ServiceUnlockAttemptPayload attempt)
			{
				if (!Accept) {
					return false;
				}
				Sent.Enqueue(attempt);
				return true;
			}

			public async Task<ServiceUnlockAttemptPayload> NextAsync()
			{
				var deadline = DateTime.UtcNow + __wait;
				while (true) {
					if (Sent.TryDequeue(out var attempt)) {
						return attempt;
					}
					Assert.True(DateTime.UtcNow < deadline, "pokušaj nije poslat u roku");
					await Task.Delay(10);
				}
			}
		}

		private static ServiceUnlockStatePayload Available(DateTimeOffset? cooldown = null) => new() { Available = true, CooldownUntilUtc = cooldown };

		private static ServiceUnlockResultPayload Result(string attemptId, string result, DateTimeOffset? cooldown = null, List<LayoutBox>? layout = null)
			=> new() { AttemptId = attemptId, Result = result, CooldownUntilUtc = cooldown, Layout = layout };

		// ─── Koordinator ───────────────────────────────────────────────────────

		[Fact]
		public async Task Without_agent_state_maintenance_is_unavailable_and_nothing_is_sent()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);

			Assert.Equal(ServiceUnlockAvailability.None, unlock.Availability);
			var outcome = await unlock.SubmitAsync(__key);

			Assert.Equal(ServiceUnlockOutcome.NoAgent, outcome.Result);
			Assert.False(unlock.IsAttemptOpen);
		}

		[Fact]
		public async Task Attempt_goes_to_agent_and_result_is_accepted_once()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			Assert.Equal(AgentResultCodes.Completed, unlock.HandleState(1, Available(), agent.Send).ResultCode);
			Assert.True(unlock.Availability.Available);

			var submit = unlock.SubmitAsync(__key);
			var attempt = await agent.NextAsync();
			Assert.Equal(__key, attempt.Code);
			Assert.True(Guid.TryParse(attempt.AttemptId, out _));
			Assert.True(unlock.IsAttemptOpen);

			Assert.Equal(AgentResultCodes.Completed, unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Wrong)).ResultCode);
			var outcome = await submit.WaitAsync(__wait);
			Assert.Equal(ServiceUnlockResults.Wrong, outcome.Result);
			Assert.Equal(attempt.AttemptId, outcome.AttemptId);

			// Drugi ishod za isti pokušaj nema dejstva.
			Assert.Equal(AgentResultCodes.InvalidRequest, unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok)).ResultCode);
			Assert.False(unlock.IsAttemptOpen);
		}

		[Fact]
		public async Task Result_from_other_connection_or_unknown_attempt_is_ignored()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var first = new Agent();
			var second = new Agent();
			unlock.HandleState(1, new ServiceUnlockStatePayload { Available = false }, first.Send);
			unlock.HandleState(2, Available(), second.Send);

			var submit = unlock.SubmitAsync(__key);
			var attempt = await second.NextAsync();
			Assert.Empty(first.Sent);       // pokušaj ide na vezu koja je poslednja javila Available

			Assert.Equal(AgentResultCodes.InvalidRequest, unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok)).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest, unlock.HandleResult(2, Result(Guid.NewGuid().ToString(), ServiceUnlockResults.Ok)).ResultCode);
			Assert.True(unlock.IsAttemptOpen);

			Assert.Equal(AgentResultCodes.Completed, unlock.HandleResult(2, Result(attempt.AttemptId, ServiceUnlockResults.NoKey)).ResultCode);
			Assert.Equal(ServiceUnlockResults.NoKey, (await submit.WaitAsync(__wait)).Result);
		}

		[Fact]
		public async Task Attempt_without_result_ends_after_timeout_and_late_result_is_ignored()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null, resultTimeout: TimeSpan.FromMilliseconds(100));
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);

			var outcome = await unlock.SubmitAsync(__key).WaitAsync(__wait);
			var attempt = await agent.NextAsync();

			Assert.Equal(ServiceUnlockOutcome.Timeout, outcome.Result);
			Assert.Equal(AgentResultCodes.InvalidRequest, unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok)).ResultCode);
		}

		[Fact]
		public async Task Closed_connection_closes_attempt_and_clears_availability()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			int changes = 0;
			unlock.AvailabilityChanged += () => Interlocked.Increment(ref changes);
			unlock.HandleState(1, Available(), agent.Send);

			var submit = unlock.SubmitAsync(__key);
			await agent.NextAsync();
			unlock.ConnectionClosed(1);

			Assert.Equal(ServiceUnlockOutcome.NoAgent, (await submit.WaitAsync(__wait)).Result);
			Assert.False(unlock.Availability.Available);
			Assert.Equal(2, Volatile.Read(ref changes));
		}

		[Fact]
		public void New_subscription_requires_new_state()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			unlock.HandleState(1, Available(), new Agent().Send);

			unlock.SubscriptionStarted(1);

			Assert.Equal(ServiceUnlockAvailability.None, unlock.Availability);
		}

		[Fact]
		public async Task Unsent_attempt_ends_without_agent()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			unlock.HandleState(1, Available(), new Agent { Accept = false }.Send);

			var outcome = await unlock.SubmitAsync(__key).WaitAsync(__wait);

			Assert.Equal(ServiceUnlockOutcome.NoAgent, outcome.Result);
			Assert.False(unlock.IsAttemptOpen);
		}

		[Fact]
		public async Task Agent_state_without_check_closes_open_attempt()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var submit = unlock.SubmitAsync(__key);
			await agent.NextAsync();

			unlock.HandleState(1, new ServiceUnlockStatePayload { Available = false }, agent.Send);

			Assert.Equal(ServiceUnlockResults.Unavailable, (await submit.WaitAsync(__wait)).Result);
		}

		[Fact]
		public async Task Cooldown_disables_maintenance_until_it_ends()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var until = DateTimeOffset.UtcNow.AddMilliseconds(300);
			unlock.HandleState(1, Available(until), new Agent().Send);
			unlock.AvailabilityChanged += () => {
				if (unlock.Availability.Available) {
					ended.TrySetResult();
				}
			};

			Assert.Equal(new ServiceUnlockAvailability(false, until), unlock.Availability);
			Assert.Equal(ServiceUnlockResults.Cooldown, (await unlock.SubmitAsync(__key)).Result);

			await ended.Task.WaitAsync(__wait);
			Assert.Equal(new ServiceUnlockAvailability(true, null), unlock.Availability);
		}

		[Fact]
		public async Task Wrong_result_that_starts_cooldown_disables_maintenance_at_once()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var submit = unlock.SubmitAsync(__key);
			var attempt = await agent.NextAsync();
			var until = DateTimeOffset.UtcNow.AddMinutes(5);

			unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Wrong, until));

			Assert.Equal(until, (await submit.WaitAsync(__wait)).CooldownUntilUtc);
			Assert.Equal(new ServiceUnlockAvailability(false, until), unlock.Availability);
		}

		[Fact]
		public async Task Ok_answers_agent_only_after_session_start()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var submit = unlock.SubmitAsync(__key);
			var attempt = await agent.NextAsync();
			List<LayoutBox> layout = [new() { DoorNumber = 1, Size = BoxSizes.M, Column = 1, Row = 1 }];

			var response = unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok, layout: layout));
			var outcome = await submit.WaitAsync(__wait);

			Assert.Equal(AgentResultCodes.InProgress, response.ResultCode);
			Assert.NotNull(response.Pending);
			Assert.False(response.Pending!.IsCompleted);
			Assert.True(outcome.IsOk);
			Assert.Equal(1, outcome.Layout!.Single().DoorNumber);

			outcome.CompleteStart(new AgentCommandResult(AgentResultCodes.Completed, "počela"));
			Assert.Equal(AgentResultCodes.Completed, (await response.Pending.WaitAsync(__wait)).ResultCode);
		}

		[Fact]
		public async Task Ok_without_start_in_time_fails_to_agent_and_session_may_not_start_later()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null, startTimeout: TimeSpan.FromMilliseconds(100));
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var submit = unlock.SubmitAsync(__key);
			var attempt = await agent.NextAsync();

			var response = unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok));
			var outcome = await submit.WaitAsync(__wait);

			Assert.Equal(AgentResultCodes.InternalError, (await response.Pending!.WaitAsync(__wait)).ResultCode);
			Assert.True(outcome.IsStartDeclined);		// MainWindowViewModel tada ni ne počinje sesiju
			Assert.False(outcome.TryBeginStart());
		}

		private sealed class StepTime : TimeProvider
		{
			public long Ticks;
			public override long GetTimestamp() => Ticks;
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
		}

		[Fact]
		public async Task Guard_after_deadline_declines_start_even_before_the_timer()
		{
			var time = new StepTime();
			using var unlock = new ServiceUnlockCoordinator(logger: null, time, startTimeout: TimeSpan.FromMinutes(10));
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var submit = unlock.SubmitAsync(__key);
			var attempt = await agent.NextAsync();
			var response = unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok));
			var outcome = await submit.WaitAsync(__wait);

			time.Ticks += TimeSpan.FromMinutes(11).Ticks;    // rok je prošao, a tajmer čekanja još nije javio istek
			Assert.False(outcome.IsStartDeclined);
			Assert.False(outcome.TryBeginStart());

			Assert.True(outcome.IsStartDeclined);
			var answer = await response.Pending!.WaitAsync(__wait);
			Assert.Equal(AgentResultCodes.InternalError, answer.ResultCode);
			Assert.Equal(ServiceUnlockOutcome.StartTimeoutMessage, answer.Message);
		}

		[Fact]
		public async Task Session_started_before_deadline_answers_with_its_own_outcome()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null, startTimeout: TimeSpan.FromMilliseconds(100));
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var submit = unlock.SubmitAsync(__key);
			var attempt = await agent.NextAsync();
			var response = unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok));
			var outcome = await submit.WaitAsync(__wait);

			Assert.False(outcome.IsStartDeclined);
			Assert.True(outcome.TryBeginStart());		// guard ulaska u workflow
			await Task.Delay(300);                  // rok prođe dok sesija počinje
			Assert.False(outcome.Decline(new AgentCommandResult(AgentResultCodes.NotReady, "kasno")));
			outcome.CompleteStart(new AgentCommandResult(AgentResultCodes.Completed, "počela"));

			Assert.Equal(AgentResultCodes.Completed, (await response.Pending!.WaitAsync(__wait)).ResultCode);
		}

		[Fact]
		public async Task Closed_attempt_is_reported_as_not_open()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			using var cts = new CancellationTokenSource();
			var submit = unlock.SubmitAsync(__key, cts.Token);
			var attempt = await agent.NextAsync();
			Assert.True(unlock.IsOpen(attempt.AttemptId));

			cts.Cancel();
			await submit.WaitAsync(__wait);

			Assert.False(unlock.IsOpen(attempt.AttemptId));
		}

		[Fact]
		public async Task Later_cooldown_of_latest_connection_ends_without_new_message()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var now = DateTimeOffset.UtcNow;
			unlock.HandleState(1, Available(now.AddMilliseconds(150)), new Agent().Send);
			unlock.HandleState(2, Available(now.AddMilliseconds(500)), new Agent().Send);

			await Task.Delay(300);
			Assert.False(unlock.Availability.Available);

			var deadline = DateTime.UtcNow + __wait;
			var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			unlock.AvailabilityChanged += () => {
				if (unlock.Availability.Available) {
					ended.TrySetResult();
				}
			};
			if (!unlock.Availability.Available) {
				await ended.Task.WaitAsync(__wait);
			}
			Assert.True(unlock.Availability.Available);
		}

		[Fact]
		public async Task Closing_entry_closes_attempt_and_later_ok_is_ignored()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			using var cts = new CancellationTokenSource();
			var submit = unlock.SubmitAsync(__key, cts.Token);
			var attempt = await agent.NextAsync();

			cts.Cancel();

			Assert.Equal(ServiceUnlockOutcome.Closed, (await submit.WaitAsync(__wait)).Result);
			Assert.Equal(AgentResultCodes.InvalidRequest, unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok)).ResultCode);
		}

		// ─── Kanal ─────────────────────────────────────────────────────────────

		private static AgentRequest Command<T>(string command, T payload, string? clientInstanceId) => new() {
			RequestId = Guid.NewGuid().ToString("N"),
			LockerId = TestAgentClient.LockerId,
			ClientInstanceId = clientInstanceId,
			Command = command,
			IssuedAtUtc = DateTimeOffset.UtcNow,
			ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(20),
			Payload = JsonSerializer.SerializeToElement(payload, AgentJson.Options),
		};

		[Fact]
		public async Task Channel_carries_brand_state_attempt_and_deferred_ok()
		{
			var status = new KioskStatusSource(TestAgentClient.LockerId, logger: null);
			status.SetLifecycle(KioskLifecycles.Ready);
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var address = TestAgentClient.NewAddress();
			await using var server = new AgentPipeServer(new AgentPipeServerOptions {
															 PipeName = address, SocketPath = address, AllowCurrentUser = true,
															 HeartbeatInterval = TimeSpan.FromSeconds(30), Brand = "Posta",
														 }, status, _ => Task.FromResult(true), logger: null, serviceUnlock: unlock);
			Assert.True(server.Start());
			await using var client = await TestAgentClient.ConnectAsync(address);

			var hello = await client.HandshakeAsync();
			Assert.Equal("Posta", hello.Brand);
			Assert.Contains(AgentCommands.ServiceUnlockResult, hello.SupportedCommands);
			Assert.Contains(AgentCommands.ServiceUnlockState, hello.SupportedCommands);

			// Bez pretplate stanje se ne prihvata.
			var early = await client.RequestAsync(Command(AgentCommands.ServiceUnlockState, Available(), status.ClientInstanceId));
			Assert.Equal(AgentResultCodes.InvalidRequest, early.ResultCode);
			Assert.False(unlock.Availability.Available);

			await client.RequestAsync(AgentCommands.SubscribeStatus);
			var noInstance = await client.RequestAsync(Command(AgentCommands.ServiceUnlockState, Available(), clientInstanceId: null));
			Assert.Equal(AgentResultCodes.InvalidRequest, noInstance.ResultCode);
			var state = await client.RequestAsync(Command(AgentCommands.ServiceUnlockState, Available(), status.ClientInstanceId));
			Assert.Equal(AgentResultCodes.Completed, state.ResultCode);
			Assert.True(unlock.Availability.Available);

			var submit = unlock.SubmitAsync(__key);
			var attempt = await client.ReadEventAsync(e => e.Event == AgentEvents.ServiceUnlockAttempt);
			Assert.Null(attempt.Status);
			Assert.Equal(status.ClientInstanceId, attempt.ClientInstanceId);
			Assert.Equal(__key, attempt.ServiceUnlock!.Code);

			var unknown = await client.RequestAsync(Command(AgentCommands.ServiceUnlockResult,
															 new ServiceUnlockResultPayload { AttemptId = attempt.ServiceUnlock.AttemptId, Result = "Maybe" },
															 status.ClientInstanceId));
			Assert.Equal(AgentResultCodes.InvalidRequest, unknown.ResultCode);

			var okRequest = Command(AgentCommands.ServiceUnlockResult, Result(attempt.ServiceUnlock.AttemptId, ServiceUnlockResults.Ok), status.ClientInstanceId);
			await client.SendAsync(okRequest);
			var outcome = await submit.WaitAsync(__wait);
			Assert.True(outcome.IsOk);
			Assert.Null(await client.TryReadAsync(TimeSpan.FromMilliseconds(200)));   // odgovor čeka početak sesije
			outcome.CompleteStart(new AgentCommandResult(AgentResultCodes.Busy, "zauzet"));
			var body = await client.ReadFrameAsync();
			var response = AgentJson.Deserialize<AgentResponse>(body!);
			Assert.Equal(okRequest.RequestId, response.RequestId);
			Assert.Equal(AgentResultCodes.Busy, response.ResultCode);
		}

		[Fact]
		public async Task Disconnect_clears_state_of_that_connection()
		{
			var status = new KioskStatusSource(TestAgentClient.LockerId, logger: null);
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var address = TestAgentClient.NewAddress();
			await using var server = new AgentPipeServer(new AgentPipeServerOptions { PipeName = address, SocketPath = address, AllowCurrentUser = true },
														 status, _ => Task.FromResult(true), logger: null, serviceUnlock: unlock);
			Assert.True(server.Start());
			await using (var client = await TestAgentClient.ConnectAsync(address)) {
				await client.HandshakeAsync();
				await client.RequestAsync(AgentCommands.SubscribeStatus);
				var state = await client.RequestAsync(Command(AgentCommands.ServiceUnlockState, Available(), status.ClientInstanceId));
				Assert.Equal(AgentResultCodes.Completed, state.ResultCode);
				Assert.True(unlock.Availability.Available);
			}

			var deadline = DateTime.UtcNow + __wait;
			while (unlock.Availability.Available) {
				Assert.True(DateTime.UtcNow < deadline, "stanje nije obrisano posle prekida veze");
				await Task.Delay(20);
			}
		}

		[Fact]
		public async Task Without_coordinator_hello_does_not_offer_service_unlock()
		{
			var status = new KioskStatusSource(TestAgentClient.LockerId, logger: null);
			var address = TestAgentClient.NewAddress();
			await using var server = new AgentPipeServer(new AgentPipeServerOptions { PipeName = address, SocketPath = address, AllowCurrentUser = true },
														 status, _ => Task.FromResult(true), logger: null);
			Assert.True(server.Start());
			await using var client = await TestAgentClient.ConnectAsync(address);

			var hello = await client.HandshakeAsync();

			Assert.DoesNotContain(AgentCommands.ServiceUnlockState, hello.SupportedCommands);
			Assert.Null(hello.Brand);
			Assert.Equal(AgentResultCodes.UnsupportedCommand, (await client.RequestAsync(AgentCommands.ServiceUnlockState)).ResultCode);
		}

		// ─── Status uređaja ────────────────────────────────────────────────────

		private static DeviceStatusViewModel DeviceStatus(ServiceUnlockCoordinator? unlock)
			=> new(barcodeScannerClient: null, posClient: null, applicationContext: null, new LanguageManager(null), logger: null, unlock) { CheckDelay = TimeSpan.Zero };

		private static void Type(NumericKeypadViewModel keypad, string code)
		{
			foreach (var digit in code) {
				keypad.KeyInputCommand.Execute($"{digit}");
			}
			keypad.KeyInputCommand.Execute("confirm");
		}

		private static async Task WaitUntilAsync(Func<bool> condition)
		{
			var deadline = DateTime.UtcNow + __wait;
			while (!condition()) {
				Assert.True(DateTime.UtcNow < deadline, "uslov nije ispunjen u roku");
				await Task.Delay(20);
			}
		}

		[Fact]
		public void Device_status_without_coordinator_has_no_maintenance()
		{
			var vm = DeviceStatus(null);

			Assert.False(vm.IsMaintenanceVisible);
			Assert.False(vm.CanStartMaintenance);
		}

		[Fact]
		public void Maintenance_follows_agent_availability()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var vm = DeviceStatus(unlock);
			Assert.True(vm.IsMaintenanceVisible);
			Assert.False(vm.CanStartMaintenance);

			unlock.HandleState(1, Available(), new Agent().Send);
			Assert.True(vm.CanStartMaintenance);

			unlock.HandleState(1, Available(DateTimeOffset.UtcNow.AddMinutes(5)), new Agent().Send);
			Assert.False(vm.CanStartMaintenance);
			Assert.NotNull(vm.MaintenanceInfo);
		}

		[Fact]
		public async Task Wrong_key_stays_on_entry_and_ok_closes_with_outcome()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var vm = DeviceStatus(unlock);

			vm.MaintenanceCommand.Execute(null);
			Assert.True(vm.IsUnlockEntryActive);
			Assert.False(vm.CanStartMaintenance);

			Type(vm.UnlockKeypad, "123");           // ispod 4 cifre „Potvrdi“ ne radi
			Assert.Empty(agent.Sent);
			vm.UnlockKeypad.Clear();
			Type(vm.UnlockKeypad, __key);
			var wrong = await agent.NextAsync();
			unlock.HandleResult(1, Result(wrong.AttemptId, ServiceUnlockResults.Wrong));
			await WaitUntilAsync(() => vm.UnlockMessage == vm["DeviceStatus.Unlock.Wrong"]);
			Assert.True(vm.IsUnlockEntryActive);
			Assert.False(vm.IsUnlockChecking);

			Type(vm.UnlockKeypad, "87654321");
			var ok = await agent.NextAsync();
			Assert.Equal("87654321", ok.Code);
			unlock.HandleResult(1, Result(ok.AttemptId, ServiceUnlockResults.Ok));

			await vm.Closed.WaitAsync(__wait);
			Assert.Equal(ok.AttemptId, vm.UnlockOutcome!.AttemptId);
		}

		[Fact]
		public async Task Closing_device_status_while_checking_rejects_late_ok()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var vm = DeviceStatus(unlock);
			vm.MaintenanceCommand.Execute(null);
			Type(vm.UnlockKeypad, __key);
			var attempt = await agent.NextAsync();
			await WaitUntilAsync(() => vm.IsUnlockChecking);

			vm.Close();
			await WaitUntilAsync(() => !unlock.IsAttemptOpen);

			Assert.Equal(AgentResultCodes.InvalidRequest, unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Ok)).ResultCode);
			Assert.Null(vm.UnlockOutcome);
		}

		[Theory]
		[InlineData("1234")]
		[InlineData("123456789012")]
		public async Task Entry_of_any_length_from_4_to_12_digits_goes_to_agent(string code)
		{
			// dužina ključa (8) se ne vidi: Agent unos druge dužine broji kao pogrešan (korisnik 27.12.2026)
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var vm = DeviceStatus(unlock);
			vm.MaintenanceCommand.Execute(null);

			Type(vm.UnlockKeypad, code);
			var attempt = await agent.NextAsync();
			Assert.Equal(code, attempt.Code);
			unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Wrong));
			await WaitUntilAsync(() => vm.UnlockMessage == vm["DeviceStatus.Unlock.Wrong"]);
			Assert.True(vm.IsUnlockEntryActive);
		}

		[Fact]
		public void Keypad_accepts_at_most_12_digits()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			unlock.HandleState(1, Available(), _ => true);
			var vm = DeviceStatus(unlock);
			vm.MaintenanceCommand.Execute(null);

			foreach (var digit in "1234567890123") {
				vm.UnlockKeypad.KeyInputCommand.Execute($"{digit}");
			}

			Assert.Equal("123456789012", vm.UnlockKeypad.Code);
		}

		[Fact]
		public async Task Idle_timeout_waits_for_key_check_and_restarts_after_outcome()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var vm = new DeviceStatusViewModel(null, null, null, new LanguageManager(null), null, unlock) {
				CheckDelay = TimeSpan.Zero, IdleTimeout = TimeSpan.FromMilliseconds(300)
			};
			await vm.Initialize().WaitAsync(__wait);
			vm.MaintenanceCommand.Execute(null);
			Type(vm.UnlockKeypad, __key);
			var attempt = await agent.NextAsync();

			await Task.Delay(800);					// rok je istekao dok Agent proverava ključ
			Assert.False(vm.Closed.IsCompleted);
			Assert.True(unlock.IsAttemptOpen);

			unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Wrong));
			await WaitUntilAsync(() => vm.UnlockMessage == vm["DeviceStatus.Unlock.Wrong"]);
			Assert.False(vm.Closed.IsCompleted);	// rok kreće od ishoda

			await vm.Closed.WaitAsync(__wait);
			Assert.Null(vm.UnlockOutcome);
		}

		[Fact]
		public async Task Cooldown_result_closes_entry()
		{
			using var unlock = new ServiceUnlockCoordinator(logger: null);
			var agent = new Agent();
			unlock.HandleState(1, Available(), agent.Send);
			var vm = DeviceStatus(unlock);
			vm.MaintenanceCommand.Execute(null);
			Type(vm.UnlockKeypad, __key);
			var attempt = await agent.NextAsync();

			unlock.HandleResult(1, Result(attempt.AttemptId, ServiceUnlockResults.Cooldown, DateTimeOffset.UtcNow.AddMinutes(5)));

			await WaitUntilAsync(() => !vm.IsUnlockEntryActive);
			Assert.Equal(vm["DeviceStatus.Unlock.TooMany"], vm.UnlockMessage);
			Assert.False(vm.CanStartMaintenance);
			Assert.NotNull(vm.MaintenanceInfo);
		}
	}
}