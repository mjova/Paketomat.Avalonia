using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TopPos.Agent.Contracts;
using TopPos.Kiosk.AgentCommunication;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>
	/// <see cref="UnrecordedPaymentOutbox"/> i komande kanala nad njim: naplata koju server nije evidentirao ostaje u redu (i posle
	/// restarta) dok je Agent ne potvrdi. Povod: RSBG-DE-Test111, 16.12.2026.
	/// </summary>
	public class UnrecordedPaymentOutboxTests : IDisposable
	{
		private sealed class ManualTime(DateTimeOffset now) : TimeProvider
		{
			public DateTimeOffset Now { get; set; } = now;

			public override DateTimeOffset GetUtcNow() => Now;
		}

		private static readonly DateTime __paidAt = new(2026, 12, 16, 8, 9, 17, DateTimeKind.Utc);
		private static readonly PaymentConfirmation __payment = new("11003654", "000069", "SIMUL001", 2m, "A69") { CreatedUtc = __paidAt };

		private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("toppos-unrecorded-");
		private readonly ManualTime _time = new(new DateTimeOffset(__paidAt));

		private string FilePath => Path.Combine(_dir.FullName, "UnrecordedPayments.json");

		public void Dispose() => _dir.Delete(recursive: true);

		private UnrecordedPaymentOutbox Create() => new(FilePath, "941", TimeSpan.FromMinutes(30), NullLogger.Instance, _time);

		[Fact]
		public void Rejected_confirmation_becomes_final_item_and_survives_restart()
		{
			var outbox = Create();
			outbox.Record(__payment, ConfirmationSendResult.Rejected, 400, "Paket registrovan sa evidencionim brojem \"2525387\" je istekao");

			var item = Assert.Single(Create().Get(50));
			Assert.Equal(UnrecordedPaymentKinds.Unrecorded, item.Kind);
			Assert.True(item.Final);
			Assert.False(item.Resolved);
			Assert.Equal(new DateTimeOffset(__paidAt), item.PaidAtUtc);
			Assert.Equal(2m, item.Amount);
			Assert.Equal("941", item.Currency);
			Assert.Equal("000069", item.TransactionId);
			Assert.Equal("SIMUL001", item.Terminal);
			Assert.Equal("A69", item.AuthorizationCode);
			Assert.Equal("11003654", item.ParcelRef);
			Assert.Equal(1, item.Attempts);
			Assert.Equal(400, item.ServerStatus);
			Assert.Contains("istekao", item.ServerMessage);
			Assert.True(Guid.TryParse(item.Id, out _));
		}

		[Fact]
		public void Retry_warns_only_after_threshold_and_resolves_on_delivery()
		{
			var outbox = Create();
			outbox.Record(__payment, ConfirmationSendResult.Retry, 401, "Neispravno korisničko ime ili lozinka");
			_time.Now += TimeSpan.FromMinutes(29);
			outbox.Record(__payment, ConfirmationSendResult.Retry, 401, "Neispravno korisničko ime ili lozinka");
			Assert.Equal(0, outbox.Count);

			_time.Now += TimeSpan.FromMinutes(1);
			outbox.Record(__payment, ConfirmationSendResult.Retry, null, null);
			var warning = Assert.Single(outbox.Get(50));
			Assert.False(warning.Final);
			Assert.False(warning.Resolved);
			Assert.Equal(3, warning.Attempts);
			Assert.Null(warning.ServerStatus);	// poslednji pokušaj bez odgovora (mreža)

			outbox.Record(__payment, ConfirmationSendResult.Delivered, 200, null);
			var resolved = Assert.Single(Create().Get(50));
			Assert.Equal(warning.Id, resolved.Id);
			Assert.True(resolved.Resolved);
			Assert.False(resolved.Final);
		}

		/// <summary>RSBG-DE-Test111: upozorenje dok se potvrda ponavlja, pa konačno odbijanje — ista stavka, isti ID.</summary>
		[Fact]
		public void Warning_becomes_final_under_same_id()
		{
			var outbox = Create();
			_time.Now += TimeSpan.FromHours(4);
			outbox.Record(__payment, ConfirmationSendResult.Retry, 401, "Neispravno korisničko ime ili lozinka");
			var warning = Assert.Single(outbox.Get(50));

			outbox.Record(__payment, ConfirmationSendResult.Rejected, 400, "Paket je istekao");

			var final = Assert.Single(outbox.Get(50));
			Assert.Equal(warning.Id, final.Id);
			Assert.True(final.Final);
			Assert.Equal(400, final.ServerStatus);
		}

		[Fact]
		public void Already_recorded_is_reported_as_possible_double_charge()
		{
			var outbox = Create();
			outbox.Record(__payment, ConfirmationSendResult.AlreadyDelivered, 400, "Za paket je već evidentirana uplata");

			var item = Assert.Single(outbox.Get(50));
			Assert.Equal(UnrecordedPaymentKinds.AlreadyRecorded, item.Kind);
			Assert.True(item.Final);
		}

		[Fact]
		public void Delivered_without_warning_leaves_no_item()
		{
			var outbox = Create();
			outbox.Record(__payment, ConfirmationSendResult.Retry, 503, null);
			outbox.Record(__payment, ConfirmationSendResult.Delivered, 200, null);

			Assert.Empty(outbox.Get(50));
			Assert.False(File.Exists(FilePath));
		}

		[Fact]
		public void Expired_confirmation_becomes_final_item()
		{
			var outbox = Create();
			outbox.RecordExpired(__payment);

			var item = Assert.Single(outbox.Get(50));
			Assert.True(item.Final);
			Assert.Equal(UnrecordedPaymentKinds.Unrecorded, item.Kind);
		}

		[Fact]
		public void Ack_removes_only_final_or_resolved_items_and_reports_count()
		{
			var outbox = Create();
			var counts = new List<int>();
			outbox.CountChanged += counts.Add;
			var other = __payment with { TransactionNumber = "000070", CreatedUtc = __paidAt.AddSeconds(32) };
			_time.Now += TimeSpan.FromHours(1);
			outbox.Record(__payment, ConfirmationSendResult.Rejected, 400, "istekao");
			outbox.Record(other, ConfirmationSendResult.Retry, 401, null);
			var items = outbox.Get(50);
			Assert.Equal(["000069", "000070"], items.Select(i => i.TransactionId));	// konačne prvo, pa najstarije

			Assert.Equal(1, outbox.Ack([items[0].Id, items[1].Id, "nepoznat"]));
			Assert.Equal(0, outbox.Ack([items[0].Id]));		// ponovljen ack

			var left = Assert.Single(Create().Get(50));
			Assert.Equal(items[1].Id, left.Id);
			Assert.Equal([1, 2, 1], counts);
		}

		/// <summary>Upozorenja koja Agent ne potvrđuje ne smeju da zaklone noviju konačnu stavku (Codex).</summary>
		[Fact]
		public void Final_items_come_before_warnings()
		{
			var outbox = Create();
			_time.Now += TimeSpan.FromHours(1);
			outbox.Record(__payment, ConfirmationSendResult.Retry, 401, null);
			var newer = __payment with { TransactionNumber = "000070", CreatedUtc = __paidAt.AddMinutes(5) };
			outbox.Record(newer, ConfirmationSendResult.Rejected, 400, null);

			var first = outbox.Get(1).Single();
			Assert.Equal("000070", first.TransactionId);
			Assert.True(first.Final);
		}

		[Fact]
		public void Get_returns_at_most_max_items()
		{
			var outbox = Create();
			for (int i = 0; i < 3; i++) {
				outbox.Record(__payment with { TransactionNumber = $"00007{i}" }, ConfirmationSendResult.Rejected, 400, null);
			}
			Assert.Equal(2, outbox.Get(2).Count);
		}

		[Fact]
		public void Server_message_is_truncated()
		{
			var outbox = Create();
			outbox.Record(__payment, ConfirmationSendResult.Rejected, 400, new string('x', 2000));

			Assert.Equal(UnrecordedPaymentOutbox.MaxServerMessageLength, Assert.Single(outbox.Get(50)).ServerMessage!.Length);
		}

		[Fact]
		public void Corrupt_file_is_preserved_and_queue_starts_empty()
		{
			File.WriteAllText(FilePath, "{ nije lista");
			var outbox = Create();

			Assert.Equal(0, outbox.Count);
			Assert.Single(_dir.GetFiles("UnrecordedPayments.json.corrupt-*"));
			outbox.Record(__payment, ConfirmationSendResult.Rejected, 400, null);
			Assert.Single(Create().Get(50));
		}

		// ─── Komande kanala ──────────────────────────────

		private static AgentRequest Request(string command, object? payload)
			=> new() { Command = command, RequestId = Guid.NewGuid().ToString(), Payload = payload == null ? null : JsonSerializer.SerializeToElement(payload, AgentJson.Options) };

		[Fact]
		public void Get_command_returns_items_and_honors_max()
		{
			var outbox = Create();
			for (int i = 0; i < 3; i++) {
				outbox.Record(__payment with { TransactionNumber = $"00007{i}" }, ConfirmationSendResult.Rejected, 400, null);
			}
			var handler = new GetUnrecordedPaymentsHandler(outbox);

			var all = handler.Handle(Request(AgentCommands.GetUnrecordedPayments, null));
			Assert.Equal(AgentResultCodes.Completed, all.ResultCode);
			Assert.Equal(3, all.Result!.Value.Deserialize<UnrecordedPaymentsResult>(AgentJson.Options)!.Items.Count);

			var two = handler.Handle(Request(AgentCommands.GetUnrecordedPayments, new GetUnrecordedPaymentsPayload { Max = 2 }));
			Assert.Equal(2, two.Result!.Value.Deserialize<UnrecordedPaymentsResult>(AgentJson.Options)!.Items.Count);

			Assert.Equal(AgentResultCodes.InvalidRequest,
						 handler.Handle(Request(AgentCommands.GetUnrecordedPayments, new GetUnrecordedPaymentsPayload { Max = 0 })).ResultCode);
		}

		/// <summary>50 stavki sa najdužim porukama servera (naša slova → \uXXXX) staje u poruku kanala: stranica se skraćuje.</summary>
		[Fact]
		public void Get_command_page_fits_channel_message()
		{
			var outbox = Create();
			for (int i = 0; i < 50; i++) {
				outbox.Record(__payment with { TransactionNumber = $"{i:D6}" }, ConfirmationSendResult.Rejected, 400, new string('š', 2000));
			}

			var response = new GetUnrecordedPaymentsHandler(outbox).Handle(Request(AgentCommands.GetUnrecordedPayments, null));

			var count = response.Result!.Value.Deserialize<UnrecordedPaymentsResult>(AgentJson.Options)!.Items.Count;
			Assert.InRange(count, 1, 49);
			var frame = JsonSerializer.SerializeToUtf8Bytes(new AgentResponse { Command = AgentCommands.GetUnrecordedPayments, ResultCode = response.ResultCode,
																				  Message = response.Message, Result = response.Result }, AgentJson.Options);
			Assert.True(frame.Length <= AgentProtocol.MaxMessageBytes, $"{frame.Length} B");
		}

		[Fact]
		public void Ack_command_removes_items_and_rejects_missing_ids()
		{
			var outbox = Create();
			outbox.Record(__payment, ConfirmationSendResult.Rejected, 400, null);
			var id = Assert.Single(outbox.Get(50)).Id;
			var handler = new AckUnrecordedPaymentsHandler(outbox);

			Assert.Equal(AgentResultCodes.InvalidRequest, handler.Handle(Request(AgentCommands.AckUnrecordedPayments, null)).ResultCode);
			Assert.Equal(AgentResultCodes.InvalidRequest,
						 handler.Handle(Request(AgentCommands.AckUnrecordedPayments, new AckUnrecordedPaymentsPayload())).ResultCode);

			var acked = handler.Handle(Request(AgentCommands.AckUnrecordedPayments, new AckUnrecordedPaymentsPayload { Ids = [id] }));
			Assert.Equal(AgentResultCodes.Completed, acked.ResultCode);
			Assert.Equal(0, outbox.Count);
		}
	}
}
