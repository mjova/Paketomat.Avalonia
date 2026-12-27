namespace TopPos.Agent.Contracts
{
	/// <summary>
	/// Pokušaj otključavanja servisa ključem (<see cref="AgentEvent.ServiceUnlock"/> uz <see cref="AgentEvents.ServiceUnlockAttempt"/>).
	/// Ugovor: v2 doc/notes/Info/Ugovor pipe komandi/ServiceUnlock.md (25.12.2026). Kiosk ključ ne zna i ne proverava;
	/// proverava ga Agent.
	/// </summary>
	public class ServiceUnlockAttemptPayload
	{
		/// <summary>GUID koji kiosk pravi za svaki unos; isti ID nosi <see cref="ServiceUnlockResultPayload.AttemptId"/>.</summary>
		public string AttemptId { get; set; } = "";

		/// <summary>
		/// Uneto, tačno kako je otkucano: <see cref="ServiceUnlockLimits.MinCodeLength"/>..<see cref="ServiceUnlockLimits.MaxCodeLength"/>
		/// cifara. Izdat ključ ima 8 cifara, ali kiosk šalje i unos druge dužine (Agent ga broji kao pogrešan), da se dužina ne vidi.
		/// </summary>
		public string Code { get; set; } = "";

		public DateTimeOffset EnteredAtUtc { get; set; }
	}

	/// <summary>Parametri komande <see cref="AgentCommands.ServiceUnlockResult"/>.</summary>
	public class ServiceUnlockResultPayload
	{
		public string AttemptId { get; set; } = "";

		/// <summary><see cref="ServiceUnlockResults"/>.</summary>
		public string Result { get; set; } = "";

		/// <summary>Kraj pauze, uz <see cref="ServiceUnlockResults.Cooldown"/> (i uz <see cref="ServiceUnlockResults.Wrong"/> koji ju je pokrenuo).</summary>
		public DateTimeOffset? CooldownUntilUtc { get; set; }

		/// <summary>
		/// Samo uz <see cref="ServiceUnlockResults.Ok"/>, opciono: raspored vrata (isti oblik i provera kao
		/// <see cref="BeginRemoteServicePayload.Layout"/>). Bez njega servisni ekran nudi unos broja vrata.
		/// </summary>
		public List<LayoutBox>? Layout { get; set; }
	}

	/// <summary>Parametri komande <see cref="AgentCommands.ServiceUnlockState"/>.</summary>
	public class ServiceUnlockStatePayload
	{
		/// <summary><c>true</c> = Agent ima važeći ključ za ovaj paketomat i može da proverava.</summary>
		public bool Available { get; set; }

		/// <summary>Aktivna pauza posle pogrešnih unosa, ili <c>null</c>.</summary>
		public DateTimeOffset? CooldownUntilUtc { get; set; }
	}

	/// <summary>Ishodi provere ključa (<see cref="ServiceUnlockResultPayload.Result"/>).</summary>
	public static class ServiceUnlockResults
	{
		public const string Ok = "Ok";
		public const string Wrong = "Wrong";
		public const string Cooldown = "Cooldown";
		public const string NoKey = "NoKey";
		public const string Unavailable = "Unavailable";

		public static bool IsKnown(string? result) => result is Ok or Wrong or Cooldown or NoKey or Unavailable;
	}

	public static class ServiceUnlockLimits
	{
		/// <summary>Najmanje cifara unosa: od toliko je „Potvrdi“ aktivno (27.12.2026; izdat ključ ima 8, što se na ekranu ne vidi).</summary>
		public const int MinCodeLength = 4;

		/// <summary>Najviše cifara unosa.</summary>
		public const int MaxCodeLength = 12;

		/// <summary>Koliko kiosk čeka <see cref="AgentCommands.ServiceUnlockResult"/> posle slanja pokušaja.</summary>
		public const int ResultTimeoutSeconds = 5;

		/// <summary>Podrazumevan rok neaktivnosti sesije <see cref="RemoteServiceKinds.LocalService"/>.</summary>
		public const int DefaultIdleTimeoutSeconds = 600;
	}
}