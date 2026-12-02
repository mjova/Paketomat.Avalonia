using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace TopPos.Release.Deb
{
	/// <summary>
	/// Čita polje <c>control</c> fajla iz <c>.deb</c>-a (kao <c>dpkg-deb -f</c>), za manifest izdanja: <c>ar</c> omotač, član
	/// <c>control.tar.gz</c> (oblik koji pravi <see cref="DebPackageBuilder"/>), fajl <c>./control</c>.
	/// </summary>
	public static class DebControlReader
	{
		private const int __headerLength = 60;

		/// <summary>Gornja granica za <c>control.tar.gz</c> (kontrolni fajlovi i skripte, nekoliko KiB).</summary>
		private const long __maxControlBytes = 16 * 1024 * 1024;

		public static string ReadField(string debPath, string field)
		{
			using var deb = File.OpenRead(debPath);
			return ReadField(deb, field, debPath);
		}

		/// <param name="deb">Ceo paket, sa pretragom (<see cref="Stream.CanSeek"/>).</param>
		/// <exception cref="InvalidDataException">Nije ispravan <c>.deb</c> ili nema polja.</exception>
		public static string ReadField(Stream deb, string field, string debPath = ".deb")
		{
			byte[] control;
			try {
				control = ControlFile(ControlMember(deb), debPath);
			}
			catch (Exception exception) when (exception is EndOfStreamException or FormatException or OverflowException) {
				throw new InvalidDataException($"{debPath}: paket je prekraćen ili oštećen.", exception);
			}
			string prefix = field + ":";
			foreach (var line in Encoding.UTF8.GetString(control).Split('\n')) {
				if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
					return line[prefix.Length..].Trim();
				}
			}
			throw new InvalidDataException($"{debPath}: control nema polje {field}.");
		}

		private static byte[] ControlMember(Stream deb)
		{
			if (Encoding.ASCII.GetString(ReadExactly(deb, 8)) != "!<arch>\n") {
				throw new InvalidDataException("Nije .deb (ar arhiva).");
			}
			while (deb.Position < deb.Length) {
				string header = Encoding.ASCII.GetString(ReadExactly(deb, __headerLength));
				string name = header[..16].TrimEnd().TrimEnd('/');
				// Dužina je decimalan broj bez znaka i mora da stane u ostatak paketa: inače Seek unazad ili ogromna alokacija.
				string sizeText = header[48..58].TrimEnd();
				if (sizeText.Length == 0 || !sizeText.All(char.IsAsciiDigit)) {
					throw new InvalidDataException($"Neispravna dužina člana '{name}': '{sizeText}'.");
				}
				long size = long.Parse(sizeText, CultureInfo.InvariantCulture);
				if (size > deb.Length - deb.Position) {
					throw new InvalidDataException($"Član '{name}' ({size} B) je duži od ostatka paketa.");
				}
				if (name == "control.tar.gz") {
					if (size > __maxControlBytes) {
						throw new InvalidDataException($"control.tar.gz ima {size} B, najviše {__maxControlBytes} B.");
					}
					return ReadExactly(deb, (int) size);
				}
				deb.Seek(size + size % 2, SeekOrigin.Current);	// članovi su poravnati na paran bajt
			}
			throw new InvalidDataException("Paket nema control.tar.gz.");
		}

		private static byte[] ControlFile(byte[] controlTarGz, string debPath)
		{
			using var gzip = new GZipStream(new MemoryStream(controlTarGz), CompressionMode.Decompress);
			using var tar = new TarReader(gzip);
			while (tar.GetNextEntry() is { } entry) {
				if (entry.Name is "./control" or "control" && entry.DataStream is { } data) {
					using var buffer = new MemoryStream();
					data.CopyTo(buffer);
					return buffer.ToArray();
				}
			}
			throw new InvalidDataException($"{debPath}: control.tar.gz nema control.");
		}

		private static byte[] ReadExactly(Stream stream, int count)
		{
			byte[] buffer = new byte[count];
			stream.ReadExactly(buffer);
			return buffer;
		}
	}
}