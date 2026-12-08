using System.Globalization;
using System.Text;

namespace TopPos.Release.Deb
{
	/// <summary>
	/// Spoljni omotač <c>.deb</c>-a: <c>ar</c> arhiva (System V varijanta).
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>System.Formats.Tar</c> pokriva tar, ali <c>ar</c> u .NET-u ne postoji — a <c>.deb</c> je <c>ar</c> arhiva sa tačno
	/// tri člana, u tačno ovom redu: <c>debian-binary</c>, <c>control.tar.gz</c>, <c>data.tar.xz</c>. Redosled nije
	/// stilski: <c>dpkg</c> čita tok i očekuje verziju formata pre svega ostalog.
	/// </para>
	/// <para>
	/// Zaglavlje člana je 60 bajtova ASCII polja poravnatih ulevo i dopunjenih razmakom. Sadržaj člana se poravnava na
	/// <b>paran</b> broj bajtova — dopuna je jedan <c>\n</c> i <b>ne</b> ulazi u prijavljenu veličinu.
	/// </para>
	/// </remarks>
	public static class ArArchiveWriter
	{
		/// <summary>Potpis na početku arhive.</summary>
		public const string Magic = "!<arch>\n";

		private const int __nameLength = 16;
		private const int __timestampLength = 12;
		private const int __ownerLength = 6;
		private const int __modeLength = 8;
		private const int __sizeLength = 10;

		/// <summary>Oznaka kraja zaglavlja; po njoj <c>ar</c> proverava da nije izgubio sinhronizaciju.</summary>
		private const string __headerTrailer = "`\n";

		public static void WriteMagic(Stream output) => output.Write(Encoding.ASCII.GetBytes(Magic));

		/// <summary>
		/// Upisuje jedan član arhive. Ime mora da stane u 16 bajtova — proširenja za duga imena (BSD <c>#1/</c>, GNU tabela
		/// imena) se namerno ne podržavaju: tri imena u <c>.deb</c>-u su fiksna.
		/// </summary>
		public static void WriteMember(Stream output, string name, byte[] content, DateTimeOffset timestamp)
		{
			if (name.Length > __nameLength) {
				throw new ArgumentException($"Ime člana ar arhive je duže od {__nameLength} bajtova: '{name}'.", nameof(name));
			}

			var header = new StringBuilder(60);
			Append(header, name, __nameLength);
			Append(header, timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), __timestampLength);
			// Vlasnik je root (0:0): NTFS ne nosi Unix vlasništvo.
			Append(header, "0", __ownerLength);
			Append(header, "0", __ownerLength);
			// Prava članova omotača, ne fajlova u paketu: 100644 (običan fajl, rw-r--r--), oktalno.
			Append(header, "100644", __modeLength);
			Append(header, content.Length.ToString(CultureInfo.InvariantCulture), __sizeLength);
			header.Append(__headerTrailer);

			output.Write(Encoding.ASCII.GetBytes(header.ToString()));
			output.Write(content);

			if (content.Length % 2 != 0) {
				output.WriteByte((byte)'\n');
			}
		}

		private static void Append(StringBuilder target, string value, int width)
		{
			if (value.Length > width) {
				throw new ArgumentException($"Polje '{value}' ne staje u {width} bajtova zaglavlja ar arhive.");
			}
			target.Append(value);
			target.Append(' ', width - value.Length);
		}
	}
}