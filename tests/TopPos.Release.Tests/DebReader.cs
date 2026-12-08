using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace TopPos.Release.Tests
{
	/// <summary>Jedan unos pročitan iz tar člana paketa.</summary>
	public sealed record ReadEntry(string Name, TarEntryType Type, UnixFileMode Mode, int Uid, int Gid, string? UserName, string? GroupName,
									TarEntryFormat Format, byte[] Data)
	{
		public string Text => Encoding.UTF8.GetString(Data);
	}

	/// <summary>Jedan član <c>ar</c> arhive, sa poljima zaglavlja kakva su upisana.</summary>
	public sealed record ReadMember(string Name, string Timestamp, string Uid, string Gid, string Mode, byte[] Data);

	/// <summary>
	/// Čitač <c>.deb</c>-a za testove (prenet iz ServiceAgent Paketomat.DebPackager.Tests): razlaže <c>ar</c> omotač i
	/// otpakuje tar članove. Namerno ne koristi gradioca — test koji bi se oslanjao na isti kod ne bi dokazao format.
	/// </summary>
	public static class DebReader
	{
		public static List<ReadMember> ReadMembers(byte[] package)
		{
			var magic = Encoding.ASCII.GetString(package, 0, 8);
			if (magic != "!<arch>\n") {
				throw new InvalidDataException($"Nije ar arhiva, potpis je '{magic}'.");
			}
			var members = new List<ReadMember>();
			var offset = 8;
			while (offset < package.Length) {
				var header = Encoding.ASCII.GetString(package, offset, 60);
				if (header[58..60] != "`\n") {
					throw new InvalidDataException($"Zaglavlje člana ne završava se sa backtick+LF nego '{header[58..60]}'.");
				}
				var size = int.Parse(header[48..58].TrimEnd());
				offset += 60;
				members.Add(new ReadMember(header[0..16].TrimEnd(), header[16..28].TrimEnd(), header[28..34].TrimEnd(), header[34..40].TrimEnd(),
											header[40..48].TrimEnd(), package[offset..(offset + size)]));
				offset += size;
				if (size % 2 != 0) {
					offset++;	// poravnanje na paran bajt
				}
			}
			return members;
		}

		public static byte[] MemberData(byte[] package, string name) => ReadMembers(package).Single(m => m.Name == name).Data;

		public static List<ReadEntry> ReadTarGz(byte[] tarGz)
		{
			using var compressed = new MemoryStream(tarGz);
			using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
			return ReadTar(gzip);
		}

		/// <summary><c>data.tar.xz</c>: raspakuje program xz (isti koji traži alat za izdanje), ne kod gradioca.</summary>
		public static List<ReadEntry> ReadTarXz(byte[] tarXz) => ReadTar(new MemoryStream(TopPos.Release.Deb.Xz.Decompress(tarXz)));

		private static List<ReadEntry> ReadTar(Stream tarStream)
		{
			using var reader = new TarReader(tarStream);
			var entries = new List<ReadEntry>();
			while (reader.GetNextEntry() is { } entry) {
				byte[] data = [];
				if (entry.DataStream is { } stream) {
					using var buffer = new MemoryStream();
					stream.CopyTo(buffer);
					data = buffer.ToArray();
				}
				var posix = Assert.IsAssignableFrom<PosixTarEntry>(entry);
				entries.Add(new ReadEntry(entry.Name, entry.EntryType, entry.Mode, entry.Uid, entry.Gid, posix.UserName, posix.GroupName,
											entry.Format, data));
			}
			return entries;
		}

		public static List<ReadEntry> ReadData(byte[] package) => ReadTarXz(MemberData(package, "data.tar.xz"));

		public static List<ReadEntry> ReadControl(byte[] package) => ReadTarGz(MemberData(package, "control.tar.gz"));
	}
}