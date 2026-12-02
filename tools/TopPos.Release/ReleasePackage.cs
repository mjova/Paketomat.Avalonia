using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TopPos.Release.Deb;

namespace TopPos.Release
{
	/// <summary>Šta ulazi u paket za server.</summary>
	/// <param name="Platform"><c>windows</c> ili <c>linux</c> (ServiceAgent PackagePlatform).</param>
	/// <param name="InstallType"><c>exe</c> (InnoSetup) ili <c>deb</c>.</param>
	public sealed record ReleasePackageSpec(
		string Version,
		string Platform,
		string InstallerPath,
		string InstallType,
		DateTimeOffset CreatedAt,
		string? GitCommit,
		string? GitBranch,
		IReadOnlyList<string> Changes);

	/// <summary>
	/// Potpisan paket izdanja za server (portal → Agent), oblik „potpisan manifest“ ServiceAgent-a (doc „Verifikacija
	/// instalacionih paketa“; generator: ServiceAgent installer/generate-release-info.ps1): ravan ZIP sa instalerom,
	/// <c>release-info.json</c> i <c>release-info.sig</c>. Manifest nosi i stari potpis instalera
	/// (<c>installer.signature</c>), koji Windows paket mora da ima, a stariji agenti samo njega proveravaju.
	/// </summary>
	public static class ReleasePackage
	{
		public const string Product = "Paketomat";
		public const string ManifestName = "release-info.json";
		public const string ManifestSignatureName = "release-info.sig";

		/// <summary>Prefiks potpisa manifesta (ServiceAgent InstallerPackageVerifier.ManifestSignaturePrefix).</summary>
		public const string ManifestSignaturePrefix = "Paketomat package manifest v1\n";

		public static readonly string[] Platforms = ["windows", "linux"];

		/// <summary>Jedini tip instalacije po platformi: Linux agent traži tačno <c>deb</c>, Windows paket je InnoSetup exe.</summary>
		public static string InstallTypeFor(string platform) => platform == "linux" ? "deb" : "exe";

		/// <summary>Arhitekture Linux paketa, Debian nazivima (kao <c>Architecture</c> u <c>.deb</c>-u i u Linux agentu).</summary>
		public static readonly string[] LinuxArchitectures = ["amd64", "arm64"];

		/// <summary>
		/// <c>arch</c> manifesta: za Linux polje <c>Architecture</c> iz samog <c>.deb</c>-a (agent ga pre instalacije poredi sa
		/// mašinom), za Windows nema polja (InnoSetup paket je samo x64).
		/// </summary>
		public static string? ArchitectureOf(string platform, string installerPath)
		{
			if (platform != "linux") {
				return null;
			}
			string architecture;
			try {
				architecture = DebControlReader.ReadField(installerPath, "Architecture");
			}
			catch (InvalidDataException exception) {
				throw new InvalidOperationException($"Linux instaler nije ispravan .deb: {exception.Message}", exception);
			}
			if (!LinuxArchitectures.Contains(architecture, StringComparer.Ordinal)) {
				throw new InvalidOperationException($"Nepoznata arhitektura paketa: '{architecture}' (dozvoljeno: {string.Join(", ", LinuxArchitectures)}).");
			}
			return architecture;
		}

		/// <summary>Manifest: tačni bajtovi koji se potpisuju i pakuju (UTF-8 bez BOM-a).</summary>
		public static byte[] Manifest(ReleasePackageSpec spec, RSA key)
		{
			if (!ReleaseLabel.IsValid(spec.Version)) {
				throw new InvalidOperationException($"Neispravna verzija izdanja: '{spec.Version}' (najviše {ReleaseLabel.MaxLength} znakova, [A-Za-z0-9._-]).");
			}
			if (!Platforms.Contains(spec.Platform, StringComparer.Ordinal)) {
				throw new InvalidOperationException($"Nepoznata platforma: '{spec.Platform}'.");
			}
			if (spec.InstallType != InstallTypeFor(spec.Platform)) {
				throw new InvalidOperationException($"install.type za {spec.Platform} mora biti {InstallTypeFor(spec.Platform)}, ne '{spec.InstallType}'.");
			}
			string fileName = Path.GetFileName(spec.InstallerPath);
			long size = new FileInfo(spec.InstallerPath).Length;
			string hash = Sha256(spec.InstallerPath);
			string signature;
			using (var installer = File.OpenRead(spec.InstallerPath)) {
				signature = Convert.ToBase64String(key.SignData(installer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
			}

			var manifest = new JsonObject {
				["product"] = Product,
				["version"] = spec.Version,
				["createdAt"] = spec.CreatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
				["gitCommit"] = spec.GitCommit,
				["gitBranch"] = spec.GitBranch,
				["changes"] = new JsonArray(spec.Changes.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
				["installer"] = new JsonObject {
					["fileName"] = fileName,
					["size"] = size,
					["hashAlgorithm"] = "SHA256",
					["hash"] = hash,
					["signatureAlgorithm"] = "RSA-SHA256",
					["signature"] = signature,
				},
				["platform"] = spec.Platform,
				// Svi fajlovi u ZIP-u osim manifesta i potpisa.
				["files"] = new JsonArray(new JsonObject { ["fileName"] = fileName, ["size"] = size, ["hash"] = hash }),
				["install"] = new JsonObject { ["type"] = spec.InstallType },
			};
			if (ArchitectureOf(spec.Platform, spec.InstallerPath) is { } architecture) {
				manifest.Insert(manifest.IndexOf("platform") + 1, "arch", architecture);
			}
			string json = manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
			byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
			if (bytes.Length > ReleasePackageVerifier.MaxManifestBytes) {
				throw new InvalidOperationException($"Manifest ima {bytes.Length} B, Agent prima najviše {ReleasePackageVerifier.MaxManifestBytes} B (kraći spisak promena).");
			}
			return bytes;
		}

		/// <summary>RSA-SHA256 (PKCS#1 v1.5) nad prefiksom i tačnim bajtovima manifesta; binarno, kao openssl dgst -sign.</summary>
		public static byte[] SignManifest(byte[] manifest, RSA key)
			=> key.SignData(ManifestSignatureInput(manifest), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

		/// <summary>Šta potpis manifesta pokriva: prefiks pa tačni bajtovi manifesta.</summary>
		public static byte[] ManifestSignatureInput(byte[] manifest) => [.. Encoding.ASCII.GetBytes(ManifestSignaturePrefix), .. manifest];

		/// <summary>Ravan ZIP: instaler, manifest, potpis manifesta. Upis kroz privremeni fajl, pa zamena.</summary>
		public static void Create(ReleasePackageSpec spec, RSA key, string zipPath)
		{
			byte[] manifest = Manifest(spec, key);
			byte[] signature = SignManifest(manifest, key);
			string temporary = zipPath + ".tmp" + Environment.ProcessId;
			try {
				using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create)) {
					zip.CreateEntryFromFile(spec.InstallerPath, Path.GetFileName(spec.InstallerPath), CompressionLevel.Optimal);
					Add(zip, ManifestName, manifest);
					Add(zip, ManifestSignatureName, signature);
				}
				File.Move(temporary, zipPath, overwrite: true);
			}
			catch {
				if (File.Exists(temporary)) {
					File.Delete(temporary);
				}
				throw;
			}
		}

		public static string Sha256(string path)
		{
			using var file = File.OpenRead(path);
			return Convert.ToHexStringLower(SHA256.HashData(file));
		}

		/// <summary>Privatni ključ (PEM, PKCS#1 ili PKCS#8 bez lozinke — kao openssl genrsa).</summary>
		public static RSA LoadKey(string pemPath)
		{
			var rsa = RSA.Create();
			rsa.ImportFromPem(File.ReadAllText(pemPath));
			return rsa;
		}

		private static void Add(ZipArchive zip, string name, byte[] content)
		{
			var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
			using var stream = entry.Open();
			stream.Write(content);
		}
	}
}