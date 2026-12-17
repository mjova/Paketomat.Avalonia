using System.Text.Json;
using TopPos.Agent.Contracts;

namespace TopPos.Kiosk.AgentCommunication
{
	/// <summary>
	/// <see cref="AgentCommands.GetUnrecordedPayments"/>: stavke reda neevidentiranih uplata, najstarije prvo. Samo čita; bez
	/// obaveznog <c>ClientInstanceId</c> i roka, pa radi i posle restarta kioska. Payload nije obavezan.
	/// </summary>
	public sealed class GetUnrecordedPaymentsHandler(UnrecordedPaymentOutbox outbox) : IAgentQueryHandler
	{
		public string Command => AgentCommands.GetUnrecordedPayments;

		public AgentCommandResult Handle(AgentRequest request)
		{
			int max = GetUnrecordedPaymentsPayload.MaxItems;
			if (request.Payload is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) }) {
				var error = RemoteServicePayloads.TryRead<GetUnrecordedPaymentsPayload>(request, out var payload);
				if (error == null && payload!.Max is < 1) {
					error = "Max mora biti najmanje 1.";
				}
				if (error != null) {
					return new(AgentResultCodes.InvalidRequest, error);
				}
				max = Math.Min(payload!.Max ?? max, GetUnrecordedPaymentsPayload.MaxItems);
			}
			var result = new UnrecordedPaymentsResult { Items = outbox.Get(max) };
			// Poruka kanala je ograničena (MaxMessageBytes); poruke servera sa našim slovima se kodiraju kao \uXXXX, pa 50 stavki
			// može da je premaši. Stranica se skraćuje dok ne stane (najmanje jedna stavka); ostatak Agent čita posle ack-a.
			var serialized = AgentJson.ToResult(result);
			while (result.Items.Count > 1 && serialized.GetRawText().Length > MaxResultChars) {
				result.Items.RemoveAt(result.Items.Count - 1);
				serialized = AgentJson.ToResult(result);
			}
			return new(AgentResultCodes.Completed, $"Stavki: {result.Items.Count}.") { Result = serialized };
		}

		// Ostatak do MaxMessageBytes je za omotač odgovora (status, poruka, ID-evi).
		internal const int MaxResultChars = AgentProtocol.MaxMessageBytes - 16 * 1024;
	}

	/// <summary>
	/// <see cref="AgentCommands.AckUnrecordedPayments"/>: Agent je stavke predao serveru, kiosk ih briše
	/// (<see cref="UnrecordedPaymentOutbox.Ack"/>). Ponovljen ack i nepoznat ID su bezopasni, pa se zahtev ne pamti i, kao
	/// čitanje, ne traži <c>ClientInstanceId</c> ni rok: ack stavki iz fajla radi i posle restarta kioska.
	/// </summary>
	public sealed class AckUnrecordedPaymentsHandler(UnrecordedPaymentOutbox outbox) : IAgentQueryHandler
	{
		public string Command => AgentCommands.AckUnrecordedPayments;

		public AgentCommandResult Handle(AgentRequest request)
		{
			var error = RemoteServicePayloads.TryRead<AckUnrecordedPaymentsPayload>(request, out var payload);
			if (error == null && payload!.Ids is not { Count: > 0 }) {
				error = "Ids je obavezan.";
			}
			if (error != null) {
				return new(AgentResultCodes.InvalidRequest, error);
			}
			int removed = outbox.Ack(payload!.Ids);
			return new(AgentResultCodes.Completed, $"Uklonjeno stavki: {removed}.");
		}
	}
}
