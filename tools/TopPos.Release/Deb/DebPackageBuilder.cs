using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TopPos.Release.Deb
{
	/// <summary>Šta ulazi u paket.</summary>
	/// <param name="Control">Polja <c>control</c> fajla; <c>Installed-Size</c> računa gradilac.</param>
	/// <param name="Payload">Fajlovi koji se instaliraju (<c>data.tar.xz</c>).</param>
	/// <param name="MaintainerScripts"><c>postinst</c> i sl. — idu u <c>control.tar.gz</c>, ne instaliraju se.</param>
	/// <param name="Timestamp">Jedno vreme za sve unose: paket od istog ulaza je isti niz bajtova.</param>
	public sealed record DebPackageSpec(
		DebControl Control,
		IReadOnlyList<DebFile> Payload,
		IReadOnlyList<DebFile> MaintainerScripts,
		DateTimeOffset Timestamp);

	/// <summary>Sastavlja <c>.deb</c>: <c>ar</c> omotač sa tri člana, bez <c>dpkg</c>-a i bez WSL-a.</summary>
	public static class DebPackageBuilder
	{
		/// <summary>Verzija formata paketa; sadržaj člana <c>debian-binary</c>.</summary>
		private const string __formatVersion = "2.0\n";

		/// <summary>Upis kroz privremeni fajl u istom folderu, pa atomska zamena: neuspeh ne odnosi prethodni paket.</summary>
		public static void WriteToFile(string path, DebPackageSpec spec)
		{
			var temporary = path + ".tmp" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
			try {
				using (var file = File.Create(temporary)) {
					Write(file, spec);
				}
				File.Move(temporary, path, overwrite: true);
			}
			catch {
				if (File.Exists(temporary)) {
					File.Delete(temporary);
				}
				throw;
			}
		}

		public static void Write(Stream output, DebPackageSpec spec)
		{
			if (spec.Payload.Count == 0) {
				throw new ArgumentException("Paket bez fajlova.", nameof(spec));
			}
			var duplicate = spec.Payload.GroupBy(f => f.TargetPath, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
			if (duplicate is not null) {
				throw new ArgumentException($"Putanja se ponavlja u paketu: '{duplicate.Key}'.", nameof(spec));
			}

			var control = spec.Control with { InstalledSizeKb = InstalledSizeKb(spec.Payload) };
			var controlFiles = new List<DebFile> {
				new("control", DebContent.FromBytes(control.RenderBytes()), DebModes.Regular),
				new("md5sums", DebContent.FromBytes(Md5Sums(spec.Payload)), DebModes.Regular),
			};
			controlFiles.AddRange(spec.MaintainerScripts);

			ArArchiveWriter.WriteMagic(output);
			ArArchiveWriter.WriteMember(output, "debian-binary", Encoding.ASCII.GetBytes(__formatVersion), spec.Timestamp);
			ArArchiveWriter.WriteMember(output, "control.tar.gz", TarGzWriter.Build(controlFiles, spec.Timestamp), spec.Timestamp);
			// Sadržaj xz-om (manji paket za prenos na flotu); kontrolni deo ostaje gzip (nekoliko KiB, čita ga i DebControlReader).
			ArArchiveWriter.WriteMember(output, "data.tar.xz", Xz.Compress(TarGzWriter.BuildTar(spec.Payload, spec.Timestamp)), spec.Timestamp);
		}

		/// <summary><c>Installed-Size</c> u KiB, po <c>dpkg</c> konvenciji zaokruženo <b>nagore</b> po fajlu.</summary>
		public static long InstalledSizeKb(IReadOnlyList<DebFile> payload) => payload.Sum(f => (f.Content.Length + 1023) / 1024);

		/// <summary><c>md5sums</c>: hash, dva razmaka, putanja <b>bez</b> vodeće kose crte; UTF-8, kao i tar imena.</summary>
		public static byte[] Md5Sums(IReadOnlyList<DebFile> payload)
		{
			var text = new StringBuilder();
			foreach (var file in payload.OrderBy(f => f.TargetPath, StringComparer.Ordinal)) {
				using var content = file.Content.Open();
				var hash = Convert.ToHexStringLower(MD5.HashData(content));
				text.Append(hash).Append("  ").Append(file.TargetPath.Replace('\\', '/').TrimStart('/')).Append('\n');
			}
			return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text.ToString());
		}

		/// <summary>Ime fajla po <c>dpkg</c> konvenciji: <c>&lt;paket&gt;_&lt;verzija&gt;_&lt;arh&gt;.deb</c>.</summary>
		public static string FileNameFor(DebControl control)
			=> string.Format(CultureInfo.InvariantCulture, "{0}_{1}_{2}.deb", control.Package, control.Version, control.Architecture);
	}
}