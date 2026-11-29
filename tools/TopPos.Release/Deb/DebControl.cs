using System.Globalization;
using System.Text;

namespace TopPos.Release.Deb
{
	/// <summary>
	/// Polja <c>control</c> fajla. Red polja i njihov pravopis su deo formata — <c>dpkg</c> ih čita kao RFC 822 zaglavlja,
	/// a <c>lintian</c> prigovara na redosled i na opis koji nije složen po pravilu.
	/// </summary>
	public sealed record DebControl
	{
		public required string Package { get; init; }
		public required string Version { get; init; }
		public required string Architecture { get; init; }
		public required string Maintainer { get; init; }

		/// <summary>Kratak opis u jednom redu, bez tačke na kraju.</summary>
		public required string Synopsis { get; init; }

		/// <summary>Duži opis; svaki red se u fajlu uvlači jednim razmakom, prazan red postaje " .".</summary>
		public string? Description { get; init; }

		public string Section { get; init; } = "admin";
		public string Priority { get; init; } = "optional";

		/// <summary>Zavisnosti, u <c>dpkg</c> sintaksi (alternative kroz <c>|</c>).</summary>
		public IReadOnlyList<string> Depends { get; init; } = [];

		/// <summary>Veličina posle instalacije, u KiB — <c>dpkg</c> je prikazuje pre instalacije.</summary>
		public long InstalledSizeKb { get; init; }

		public string Render()
		{
			var text = new StringBuilder();
			text.Append("Package: ").Append(Package).Append('\n');
			text.Append("Version: ").Append(Version).Append('\n');
			text.Append("Architecture: ").Append(Architecture).Append('\n');
			text.Append("Maintainer: ").Append(Maintainer).Append('\n');

			if (InstalledSizeKb > 0) {
				text.Append("Installed-Size: ").Append(InstalledSizeKb.ToString(CultureInfo.InvariantCulture)).Append('\n');
			}
			if (Depends.Count > 0) {
				text.Append("Depends: ").Append(string.Join(", ", Depends)).Append('\n');
			}

			text.Append("Section: ").Append(Section).Append('\n');
			text.Append("Priority: ").Append(Priority).Append('\n');
			text.Append("Description: ").Append(Synopsis).Append('\n');

			if (!string.IsNullOrWhiteSpace(Description)) {
				foreach (var line in Description.Replace("\r\n", "\n").Split('\n')) {
					// Nastavak opisa mora da počne razmakom; prazan red se piše kao " ." jer bi inače završio polje i ostatak
					// opisa postao nepoznato zaglavlje.
					text.Append(line.Length == 0 ? " ." : " " + line).Append('\n');
				}
			}

			return text.ToString();
		}

		/// <summary>Kontrolni fajlovi su tekst sa LF krajevima i bez BOM-a — sastavljaju se na Windows-u.</summary>
		public byte[] RenderBytes() => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(Render());
	}
}