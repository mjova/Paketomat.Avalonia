using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace TopPos.Release.Deb
{
	/// <summary>
	/// Pisač tar članova <c>.deb</c>-a: <c>control.tar.gz</c> i nekompresovan tar za <c>data.tar.xz</c> (<see cref="Xz"/>).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Format je <b>eksplicitno USTAR</b>. <c>TarWriter</c> podrazumevano piše PAX, koji svaki unos prati dodatnim
	/// zaglavljem; <c>dpkg</c> na starijim distribucijama to ne mora da prihvati.
	/// </para>
	/// <para>
	/// Vlasnik je svuda <c>root:root</c> (0:0) i prava se zadaju eksplicitno — NTFS ne nosi ni jedno ni drugo.
	/// </para>
	/// <para>
	/// Direktorijumi se upisuju pre fajlova u njima, i oni koje sistem već ima (<c>./usr/</c>, <c>./usr/lib/</c>): tako
	/// radi i <c>dpkg-deb</c>.
	/// </para>
	/// </remarks>
	public static class TarGzWriter
	{
		/// <summary>USTAR ime staje u 100 <b>bajtova</b>, uz opcioni prefiks od 155 bajtova koji se deli na kosoj crti.</summary>
		private const int __ustarNameLength = 100;
		private const int __ustarPrefixLength = 155;

		/// <summary>USTAR veličinu nosi u 12 oktalnih cifara, pa fajl od 8 GiB i više u njega ne staje.</summary>
		private const long __ustarMaxFileSize = 8L * 1024 * 1024 * 1024;

		public static byte[] Build(IReadOnlyList<DebFile> files, DateTimeOffset timestamp)
		{
			using var raw = new MemoryStream();
			using (var gzip = new GZipStream(raw, CompressionLevel.Optimal, leaveOpen: true)) {
				gzip.Write(BuildTar(files, timestamp));
			}
			return raw.ToArray();
		}

		/// <summary>Tar bez kompresije (USTAR, root:root, direktorijumi pre fajlova).</summary>
		public static byte[] BuildTar(IReadOnlyList<DebFile> files, DateTimeOffset timestamp)
		{
			using var raw = new MemoryStream();

			using (var tar = new TarWriter(raw, TarEntryFormat.Ustar, leaveOpen: true)) {
				foreach (var directory in DirectoriesOf(files)) {
					tar.WriteEntry(DirectoryEntry(directory, timestamp));
				}
				foreach (var file in files.OrderBy(f => f.TargetPath, StringComparer.Ordinal)) {
					using var content = file.Content.Open();
					tar.WriteEntry(FileEntry(file, content, timestamp));
				}
			}

			return raw.ToArray();
		}

		/// <summary>Svi direktorijumi koje fajlovi podrazumevaju, od korena nadole (roditelj pre deteta).</summary>
		internal static IReadOnlyList<string> DirectoriesOf(IReadOnlyList<DebFile> files)
		{
			var directories = new SortedSet<string>(StringComparer.Ordinal);
			foreach (var file in files) {
				var path = Normalize(file.TargetPath);
				var slash = path.LastIndexOf('/');
				while (slash > 0) {
					directories.Add(path[..slash]);
					slash = path.LastIndexOf('/', slash - 1);
				}
			}

			// Ordinal poredak nije „roditelj pre deteta“ ("opt-x" < "opt/"), pa se sortira po dubini.
			return directories
				.OrderBy(d => d.Count(c => c == '/'))
				.ThenBy(d => d, StringComparer.Ordinal)
				.ToList();
		}

		private static UstarTarEntry DirectoryEntry(string path, DateTimeOffset timestamp)
		{
			var entry = new UstarTarEntry(TarEntryType.Directory, Validate("./" + path + "/")) {
				Mode = DebModes.Directory,
				ModificationTime = timestamp,
			};
			SetRootOwner(entry);
			return entry;
		}

		private static UstarTarEntry FileEntry(DebFile file, Stream content, DateTimeOffset timestamp)
		{
			if (file.Content.Length >= __ustarMaxFileSize) {
				throw new InvalidOperationException($"Fajl je 8 GiB ili veći, a USTAR veličinu nosi u 12 oktalnih cifara: '{file.TargetPath}'.");
			}
			var entry = new UstarTarEntry(TarEntryType.RegularFile, Validate("./" + Normalize(file.TargetPath))) {
				Mode = file.Mode,
				ModificationTime = timestamp,
				DataStream = content,
			};
			SetRootOwner(entry);
			return entry;
		}

		private static void SetRootOwner(UstarTarEntry entry)
		{
			entry.Uid = 0;
			entry.Gid = 0;
			entry.UserName = "root";
			entry.GroupName = "root";
		}

		private static string Normalize(string targetPath) => targetPath.Replace('\\', '/').TrimStart('/');

		/// <remarks>Mere se <b>bajtovi</b>, ne znaci: ime se upisuje kao UTF-8.</remarks>
		private static string Validate(string name)
		{
			if (Encoding.UTF8.GetByteCount(name) <= __ustarNameLength) {
				return name;
			}
			// Pisač deli ime na prefiks + ime po kosoj crti; mora da postoji crta koja ostavlja oba dela u granicama.
			for (var split = name.IndexOf('/'); split >= 0; split = name.IndexOf('/', split + 1)) {
				if (Encoding.UTF8.GetByteCount(name[..split]) > __ustarPrefixLength) {
					break;
				}
				if (Encoding.UTF8.GetByteCount(name[(split + 1)..]) <= __ustarNameLength) {
					return name;
				}
			}
			throw new InvalidOperationException($"Putanja ne staje u USTAR zaglavlje ({__ustarPrefixLength}+{__ustarNameLength} bajtova): '{name}'.");
		}
	}
}