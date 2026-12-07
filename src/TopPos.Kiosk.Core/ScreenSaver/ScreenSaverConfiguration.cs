using System.Text.Json;
using System.Text.Json.Serialization;

namespace TopPos.Kiosk
{
	/// <summary>
	/// v4: čuvar ekrana (sekcija <c>ScreenSaver</c> u app-configuration.json). Na Windows-u (v2) ga je palio sistem (3D Text kroz
	/// politiku Agenta); pod cage-om sistemskog čuvara nema, pa ga crta kiosk. Odluka korisnika 7.12.2026: ugrađen u kiosk,
	/// podešavanja u config-u (Agent ih šalje na više paketomata odjednom).
	/// Čita se tolerantno (<see cref="ScreenSaverConfigurationJsonConverter"/>): pogrešan tip vrednosti (npr. <c>null</c> ili
	/// tekst umesto broja) ne obara čitanje celog config-a, nego daje podrazumevanu vrednost i upozorenje.
	/// </summary>
	[JsonConverter(typeof(ScreenSaverConfigurationJsonConverter))]
	public class ScreenSaverConfiguration
	{
		public const int DefaultIdleTimeInSeconds = 180;
		public const int MinIdleTimeInSeconds = 30;
		public const int MaxIdleTimeInSeconds = 3600;
		public const int DefaultMoveIntervalInSeconds = 10;
		public const int MinMoveIntervalInSeconds = 2;
		public const int MaxMoveIntervalInSeconds = 60;
		public const int MaxTextLength = 200;
		public const string DefaultText = "Dodirni ekran";
		public const string DefaultTextColor = "White";

		// Upozorenja čitanja (pogrešan tip vrednosti); Normalize ih vraća sa svojima.
		private readonly List<string> _readWarnings = [];

		public bool Enabled { get; set; } = true;

		/// <summary>Koliko dugo nema aktivnosti pre paljenja.</summary>
		public int IdleTimeInSeconds { get; set; } = DefaultIdleTimeInSeconds;

		/// <summary>
		/// Tekst čuvara; novi red (npr. isti tekst na više jezika, svaki u svom redu) je JSON <c>\n</c> ili dva znaka <c>\</c> i
		/// <c>n</c> — portal ima polje u jednom redu, pa operater kuca baš njih (<see cref="Normalize"/> ih pretvara).
		/// </summary>
		public string Text { get; set; } = DefaultText;

		/// <summary>Boja teksta (ime, npr. <c>White</c>, <c>Orange</c>, <c>Yellow</c>, ili <c>#RRGGBB</c>); pozadina je crna.</summary>
		public string TextColor { get; set; } = DefaultTextColor;

		/// <summary>Na koliko sekundi tekst skače na novo mesto (da se ništa ne ureže u ekran).</summary>
		public int MoveIntervalInSeconds { get; set; } = DefaultMoveIntervalInSeconds;

		internal void AddReadWarning(string warning) => _readWarnings.Add(warning);

		/// <summary>
		/// Neispravne vrednosti zamenjuje podrazumevanim i vraća upozorenja za log (i ona iz čitanja). Čuvar se zbog greške u
		/// config-u ne gasi: paketomat bez njega bi urezao poruku u ekran (najviše baš kad nije u funkciji). Boju proverava
		/// prikaz (<paramref name="isValidColor"/>), jer jezgro ne zna imena boja.
		/// </summary>
		public IReadOnlyList<string> Normalize(Func<string, bool> isValidColor)
		{
			var warnings = new List<string>(_readWarnings);
			_readWarnings.Clear();
			if (IdleTimeInSeconds is < MinIdleTimeInSeconds or > MaxIdleTimeInSeconds) {
				warnings.Add($"ScreenSaver.{nameof(IdleTimeInSeconds)} je {IdleTimeInSeconds}, a mora biti {MinIdleTimeInSeconds}..{MaxIdleTimeInSeconds}: koristi se {DefaultIdleTimeInSeconds}.");
				IdleTimeInSeconds = DefaultIdleTimeInSeconds;
			}
			if (MoveIntervalInSeconds is < MinMoveIntervalInSeconds or > MaxMoveIntervalInSeconds) {
				warnings.Add($"ScreenSaver.{nameof(MoveIntervalInSeconds)} je {MoveIntervalInSeconds}, a mora biti {MinMoveIntervalInSeconds}..{MaxMoveIntervalInSeconds}: koristi se {DefaultMoveIntervalInSeconds}.");
				MoveIntervalInSeconds = DefaultMoveIntervalInSeconds;
			}
			Text = Text?.Replace("\\n", "\n")!;
			if (string.IsNullOrWhiteSpace(Text) || Text.Length > MaxTextLength) {
				warnings.Add($"ScreenSaver.{nameof(Text)} mora biti neprazan, do {MaxTextLength} znakova: koristi se \"{DefaultText}\".");
				Text = DefaultText;
			}
			if (string.IsNullOrWhiteSpace(TextColor) || !isValidColor(TextColor)) {
				warnings.Add($"ScreenSaver.{nameof(TextColor)} \"{TextColor}\" nije boja: koristi se {DefaultTextColor}.");
				TextColor = DefaultTextColor;
			}
			return warnings;
		}
	}

	/// <summary>
	/// Tolerantno čitanje sekcije <c>ScreenSaver</c>: vrednost pogrešnog tipa ostaje podrazumevana, uz upozorenje
	/// (<see cref="ScreenSaverConfiguration.Normalize"/>). Imena ključeva se porede tačno, kao za ostale sekcije (razlikuju se mala i velika
	/// slova); nepoznati ključevi se preskaču.
	/// </summary>
	internal sealed class ScreenSaverConfigurationJsonConverter : JsonConverter<ScreenSaverConfiguration>
	{
		public override ScreenSaverConfiguration Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
		{
			using var document = JsonDocument.ParseValue(ref reader);
			var root = document.RootElement;
			var settings = new ScreenSaverConfiguration();
			if (root.ValueKind != JsonValueKind.Object) {
				settings.AddReadWarning($"ScreenSaver nije objekat ({Shorten(root)}): koriste se podrazumevane vrednosti.");
				return settings;
			}
			foreach (var property in root.EnumerateObject()) {
				var value = property.Value;
				switch (property.Name) {
					case nameof(ScreenSaverConfiguration.Enabled):
						if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) {
							settings.Enabled = value.GetBoolean();
						}
						else {
							Warn(settings, property, "true ili false", settings.Enabled ? "true" : "false");
						}
						break;
					case nameof(ScreenSaverConfiguration.IdleTimeInSeconds):
						if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int idle)) {
							settings.IdleTimeInSeconds = idle;
						}
						else {
							Warn(settings, property, "ceo broj", settings.IdleTimeInSeconds.ToString());
						}
						break;
					case nameof(ScreenSaverConfiguration.MoveIntervalInSeconds):
						if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int move)) {
							settings.MoveIntervalInSeconds = move;
						}
						else {
							Warn(settings, property, "ceo broj", settings.MoveIntervalInSeconds.ToString());
						}
						break;
					case nameof(ScreenSaverConfiguration.Text):
						if (value.ValueKind == JsonValueKind.String) {
							settings.Text = value.GetString()!;
						}
						else {
							Warn(settings, property, "tekst", $"\"{settings.Text}\"");
						}
						break;
					case nameof(ScreenSaverConfiguration.TextColor):
						if (value.ValueKind == JsonValueKind.String) {
							settings.TextColor = value.GetString()!;
						}
						else {
							Warn(settings, property, "tekst", settings.TextColor);
						}
						break;
				}
			}
			return settings;
		}

		public override void Write(Utf8JsonWriter writer, ScreenSaverConfiguration value, JsonSerializerOptions options)
		{
			writer.WriteStartObject();
			writer.WriteBoolean(nameof(ScreenSaverConfiguration.Enabled), value.Enabled);
			writer.WriteNumber(nameof(ScreenSaverConfiguration.IdleTimeInSeconds), value.IdleTimeInSeconds);
			writer.WriteString(nameof(ScreenSaverConfiguration.Text), value.Text);
			writer.WriteString(nameof(ScreenSaverConfiguration.TextColor), value.TextColor);
			writer.WriteNumber(nameof(ScreenSaverConfiguration.MoveIntervalInSeconds), value.MoveIntervalInSeconds);
			writer.WriteEndObject();
		}

		private static void Warn(ScreenSaverConfiguration settings, JsonProperty property, string expected, string used)
			=> settings.AddReadWarning($"ScreenSaver.{property.Name} je {Shorten(property.Value)}, a mora biti {expected}: koristi se {used}.");

		private static string Shorten(JsonElement value)
		{
			string text = value.GetRawText();
			return text.Length <= 40 ? text : text[..40] + "…";
		}
	}
}
