using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TopPos.Release.Deb;

namespace TopPos.Release
{
	/// <summary>
	/// Provera paketa kao na serveru i u Agentu (ServiceAgent InstallerPackageVerifier, oblik „potpisan manifest“), na kraju
	/// build-a: paket koji ovde ne prođe ne sme na portal. Vraća spisak grešaka (prazan = ispravan).
	/// </summary>
	public static class ReleasePackageVerifier
	{
		public const int MaxManifestBytes = 1024 * 1024;
		public const int MaxSignatureBytes = 4096;

		public static IReadOnlyList<string> Verify(string zipPath, RSA publicKey, string expectedPlatform)
		{
			var errors = new List<string>();
			using var zip = ZipFile.OpenRead(zipPath);
			var entries = zip.Entries.ToDictionary(e => e.FullName, StringComparer.Ordinal);
			if (entries.Keys.Any(n => n.Contains('/') || n.Contains('\\'))) {
				errors.Add("ZIP nije ravan (ima foldere).");
			}
			if (!entries.TryGetValue(ReleasePackage.ManifestName, out var manifestEntry)
				|| !entries.TryGetValue(ReleasePackage.ManifestSignatureName, out var signatureEntry)) {
				errors.Add($"Nema {ReleasePackage.ManifestName} ili {ReleasePackage.ManifestSignatureName}.");
				return errors;
			}
			// Granice ServiceAgent InstallerPackageVerifier-a: veći manifest ili potpis Agent odbija.
			if (manifestEntry.Length > MaxManifestBytes || signatureEntry.Length > MaxSignatureBytes) {
				errors.Add($"Manifest je veći od {MaxManifestBytes} B ili potpis od {MaxSignatureBytes} B.");
				return errors;
			}
			byte[] manifest = Read(manifestEntry);
			byte[] signature = Read(signatureEntry);
			if (manifest.AsSpan().StartsWith(Encoding.UTF8.Preamble)) {
				errors.Add("Manifest ima BOM.");
			}
			if (!publicKey.VerifyData(ReleasePackage.ManifestSignatureInput(manifest), signature,
										HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) {
				errors.Add("Potpis manifesta nije ispravan.");
			}

			using var document = JsonDocument.Parse(manifest);
			var root = document.RootElement;
			if (!string.Equals(root.GetProperty("product").GetString()?.Trim(), ReleasePackage.Product, StringComparison.OrdinalIgnoreCase)) {
				errors.Add("product nije Paketomat.");
			}
			if (root.GetProperty("platform").GetString() != expectedPlatform) {
				errors.Add($"platform nije {expectedPlatform}.");
			}
			string? version = root.GetProperty("version").GetString();
			if (version == null || !ReleaseLabel.IsValid(version)) {
				errors.Add($"Neispravna verzija: '{version}'.");
			}

			// files: svaki fajl osim manifesta i potpisa, tačno ime, veličina i SHA256; bez viška i duplikata.
			var listed = root.GetProperty("files").EnumerateArray().ToList();
			var names = listed.Select(f => f.GetProperty("fileName").GetString()!).ToList();
			var payload = entries.Keys.Where(n => n != ReleasePackage.ManifestName && n != ReleasePackage.ManifestSignatureName).ToList();
			if (names.Count != names.Distinct(StringComparer.Ordinal).Count() || !names.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(payload.OrderBy(n => n, StringComparer.Ordinal))) {
				errors.Add("files ne odgovara sadržaju ZIP-a.");
			}
			foreach (var file in listed) {
				string name = file.GetProperty("fileName").GetString()!;
				if (!entries.TryGetValue(name, out var entry)) {
					continue;
				}
				byte[] data = Read(entry);
				if (data.Length != file.GetProperty("size").GetInt64() || Convert.ToHexStringLower(SHA256.HashData(data)) != file.GetProperty("hash").GetString()) {
					errors.Add($"Veličina ili hash za {name} se ne poklapa.");
				}
			}

			var installer = root.GetProperty("installer");
			string installerName = installer.GetProperty("fileName").GetString()!;
			if (!names.Contains(installerName, StringComparer.Ordinal) || !entries.TryGetValue(installerName, out var installerEntry)) {
				errors.Add("installer.fileName nije na spisku files.");
				return errors;
			}
			byte[] installerBytes = Read(installerEntry);
			// Stari oblik (stariji agenti, Windows): installer.size i installer.hash moraju odgovarati instaleru.
			if (installer.GetProperty("size").GetInt64() != installerBytes.Length
				|| installer.GetProperty("hash").GetString() != Convert.ToHexStringLower(SHA256.HashData(installerBytes))) {
				errors.Add("installer.size ili installer.hash se ne poklapa sa instalerom.");
			}
			if (!root.TryGetProperty("install", out var install) || install.GetProperty("type").GetString() != ReleasePackage.InstallTypeFor(expectedPlatform)) {
				errors.Add($"install.type nije {ReleasePackage.InstallTypeFor(expectedPlatform)}.");
			}
			if (!publicKey.VerifyData(installerBytes, Convert.FromBase64String(installer.GetProperty("signature").GetString()!),
										HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) {
				errors.Add("Potpis instalera nije ispravan.");
			}
			bool windowsInstaller = installerName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && installerBytes.AsSpan().StartsWith("MZ"u8);
			bool deb = installerName.EndsWith(".deb", StringComparison.Ordinal) && installerBytes.AsSpan().StartsWith("!<arch>\n"u8);
			if (expectedPlatform == "windows" && !windowsInstaller) {
				errors.Add("Windows instaler nije .exe (MZ).");
			}
			if (expectedPlatform == "linux" && !deb) {
				errors.Add("Linux instaler nije .deb (ar).");
			}

			// arch: Linux paket ga nosi i mora da se slaže sa Architecture iz samog .deb-a; Windows paket ga nema.
			string? arch = root.TryGetProperty("arch", out var archElement) ? archElement.GetString() : null;
			if (expectedPlatform == "windows" && arch is not null) {
				errors.Add("Windows paket ne nosi arch.");
			}
			if (expectedPlatform == "linux" && deb) {
				string? debArchitecture = DebArchitecture(installerBytes);
				if (arch is null || !ReleasePackage.LinuxArchitectures.Contains(arch, StringComparer.Ordinal) || arch != debArchitecture) {
					errors.Add($"arch '{arch}' nije Architecture iz .deb-a ('{debArchitecture}').");
				}
			}
			return errors;
		}

		private static string? DebArchitecture(byte[] deb)
		{
			try {
				return DebControlReader.ReadField(new MemoryStream(deb, writable: false), "Architecture");
			}
			catch (InvalidDataException) {
				return null;
			}
		}

		private static byte[] Read(ZipArchiveEntry entry)
		{
			using var stream = entry.Open();
			using var buffer = new MemoryStream();
			stream.CopyTo(buffer);
			return buffer.ToArray();
		}
	}
}