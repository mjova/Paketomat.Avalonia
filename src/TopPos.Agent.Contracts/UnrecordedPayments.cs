namespace TopPos.Agent.Contracts
{
	/// <summary>
	/// Parametri komande <see cref="AgentCommands.GetUnrecordedPayments"/> (<see cref="AgentRequest.Payload"/>); payload nije
	/// obavezan.
	/// </summary>
	public class GetUnrecordedPaymentsPayload
	{
		/// <summary>Najviše stavki u odgovoru; podrazumevano i najviše <see cref="MaxItems"/>.</summary>
		public int? Max { get; set; }

		public const int MaxItems = 50;
	}

	/// <summary>Rezultat komande <see cref="AgentCommands.GetUnrecordedPayments"/> (<see cref="AgentResponse.Result"/>).</summary>
	public class UnrecordedPaymentsResult
	{
		/// <summary>Stavke, najstarije prvo.</summary>
		public List<UnrecordedPayment> Items { get; set; } = [];
	}

	/// <summary>Parametri komande <see cref="AgentCommands.AckUnrecordedPayments"/> (<see cref="AgentRequest.Payload"/>).</summary>
	public class AckUnrecordedPaymentsPayload
	{
		/// <summary><see cref="UnrecordedPayment.Id"/> stavki koje je server primio.</summary>
		public List<string> Ids { get; set; } = [];
	}

	/// <summary>
	/// Uplata koju je kiosk naplatio karticom, a server je nije evidentirao (zahtev: v2 doc/notes/Info/Ugovor pipe komandi/
	/// UnrecordedPayments.md; povod RSBG-DE-Test111, 16.12.2026). Bez broja kartice i telefona.
	/// </summary>
	public class UnrecordedPayment
	{
		/// <summary>Stabilan ID (GUID): ista uplata zadržava ga kroz sva stanja.</summary>
		public string Id { get; set; } = "";

		/// <summary><see cref="UnrecordedPaymentKinds"/>.</summary>
		public string Kind { get; set; } = "";

		/// <summary>
		/// <c>true</c>: kiosk je odustao od potvrde (server je trajno odbio, ili je prošlo 48 h). <c>false</c>: kiosk još šalje
		/// potvrdu, ali dugo bez uspeha (upozorenje).
		/// </summary>
		public bool Final { get; set; }

		/// <summary>Stavka upozorenja (<see cref="Final"/>=false) čiju je potvrdu server na kraju primio; čeka ack.</summary>
		public bool Resolved { get; set; }

		/// <summary>Trenutak naplate.</summary>
		public DateTimeOffset PaidAtUtc { get; set; }

		public decimal Amount { get; set; }

		/// <summary>Numerički ISO 4217 kod valute iz konfiguracije POS-a (npr. <c>941</c>).</summary>
		public string? Currency { get; set; }

		/// <summary>Broj transakcije sa POS terminala.</summary>
		public string? TransactionId { get; set; }

		/// <summary>TID POS terminala.</summary>
		public string? Terminal { get; set; }

		/// <summary>Autorizacioni kod sa POS terminala (za povraćaj preko banke).</summary>
		public string? AuthorizationCode { get; set; }

		/// <summary>Kod za preuzimanje paketa (kiosk pri preuzimanju ne zna barkod pošiljke).</summary>
		public string? ParcelRef { get; set; }

		/// <summary>Broj pokušaja potvrde od poslednjeg pokretanja kioska (uključujući prvi, u toku plaćanja).</summary>
		public int Attempts { get; set; }

		public DateTimeOffset? LastAttemptAtUtc { get; set; }

		/// <summary>HTTP kod poslednjeg odgovora servera; <c>null</c> kad odgovora nije bilo (mreža, istek vremena).</summary>
		public int? ServerStatus { get; set; }

		/// <summary>Poruka servera iz poslednjeg odgovora, najviše 500 znakova.</summary>
		public string? ServerMessage { get; set; }
	}

	/// <summary>Vrednosti <see cref="UnrecordedPayment.Kind"/>.</summary>
	public static class UnrecordedPaymentKinds
	{
		/// <summary>Server uplatu nije evidentirao.</summary>
		public const string Unrecorded = "Unrecorded";

		/// <summary>
		/// Server javlja da je uplata za ovaj paket već evidentirana. Ne kaže da li baš ova transakcija: ako je evidentirana druga,
		/// naplata je dupla — proveriti.
		/// </summary>
		public const string AlreadyRecorded = "AlreadyRecorded";
	}
}
