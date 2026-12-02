using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TopPos.Release.Deb;
using Xunit;

namespace TopPos.Release.Tests
{
	/// <summary>Potpisan paket za server: manifest, potpisi i provera kao u ServiceAgent-u.</summary>
	public sealed class ReleasePackageTests : IDisposable
	{
		private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("toppos-release-zip-");
		private readonly RSA _key = RSA.Create(2048);

		public void Dispose()
		{
			_key.Dispose();
			_dir.Delete(recursive: true);
		}

		private string Installer(string name, byte[] content)
		{
			string path = Path.Combine(_dir.FullName, name);
			File.WriteAllBytes(path, content);
			return path;
		}

		/// <summary>Pravi mali .deb (isti gradilac kao izdanje), da manifest može da pročita Architecture.</summary>
		/// <param name="fileArchitecture">Arhitektura u imenu fajla, kad treba da se razlikuje od polja u control-u.</param>
		private string Deb(string architecture = "amd64", string? fileArchitecture = null)
		{
			var control = new DebControl { Package = "toppos-kiosk", Version = "4.0.3", Architecture = architecture, Maintainer = "TopPos", Synopsis = "Kiosk" };
			using var output = new MemoryStream();
			DebPackageBuilder.Write(output, new DebPackageSpec(control,
				[new DebFile("opt/toppos-kiosk/paketomat.ver", DebContent.FromBytes("4.0.3\n"u8.ToArray()), DebModes.Regular)], [],
				new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero)));
			return Installer(DebPackageBuilder.FileNameFor(control with { Architecture = fileArchitecture ?? architecture }), output.ToArray());
		}

		private string Exe() => Installer("Paketomat_Setup_4.0.3.exe", [.. "MZ"u8, .. new byte[100]]);

		private string Create(string installer, string platform, string version = "4.0.3")
		{
			string zip = Path.Combine(_dir.FullName, $"paket-{platform}.zip");
			ReleasePackage.Create(new ReleasePackageSpec(version, platform, installer, platform == "linux" ? "deb" : "exe",
															new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero), "cdc2e8e", "main",
															["- Šifra u logu (abc1234, 2026-11-29)"]), _key, zip);
			return zip;
		}

		[Theory]
		[InlineData("linux")]
		[InlineData("windows")]
		public void Package_passes_verification(string platform)
		{
			string zip = Create(platform == "linux" ? Deb() : Exe(), platform);

			Assert.Empty(ReleasePackageVerifier.Verify(zip, _key, platform));
		}

		[Fact]
		public void Zip_is_flat_with_installer_manifest_and_signature()
		{
			using var zip = ZipFile.OpenRead(Create(Deb(), "linux"));

			Assert.Equal(["release-info.json", "release-info.sig", "toppos-kiosk_4.0.3_amd64.deb"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
		}

		[Fact]
		public void Manifest_has_agent_fields_without_bom()
		{
			using var zip = ZipFile.OpenRead(Create(Deb(), "linux"));
			byte[] manifest = Read(zip, "release-info.json");

			Assert.False(manifest.AsSpan().StartsWith(Encoding.UTF8.Preamble));
			var root = JsonDocument.Parse(manifest).RootElement;
			Assert.Equal("Paketomat", root.GetProperty("product").GetString());
			Assert.Equal("4.0.3", root.GetProperty("version").GetString());
			Assert.Equal("linux", root.GetProperty("platform").GetString());
			Assert.Equal("amd64", root.GetProperty("arch").GetString());
			Assert.Equal("deb", root.GetProperty("install").GetProperty("type").GetString());
			Assert.Equal("2026-11-29T12:00:00Z", root.GetProperty("createdAt").GetString());
			Assert.Equal("RSA-SHA256", root.GetProperty("installer").GetProperty("signatureAlgorithm").GetString());
			Assert.Equal("- Šifra u logu (abc1234, 2026-11-29)", root.GetProperty("changes")[0].GetString());
			var file = Assert.Single(root.GetProperty("files").EnumerateArray());
			Assert.Equal("toppos-kiosk_4.0.3_amd64.deb", file.GetProperty("fileName").GetString());
		}

		[Fact]
		public void Arch_comes_from_the_deb_and_windows_package_has_none()
		{
			using (var zip = ZipFile.OpenRead(Create(Deb("arm64"), "linux"))) {
				Assert.Equal("arm64", JsonDocument.Parse(Read(zip, "release-info.json")).RootElement.GetProperty("arch").GetString());
			}
			using (var zip = ZipFile.OpenRead(Create(Exe(), "windows"))) {
				Assert.False(JsonDocument.Parse(Read(zip, "release-info.json")).RootElement.TryGetProperty("arch", out _));
			}
		}

		[Fact]
		public void Arch_is_read_from_control_not_from_file_name()
		{
			using var zip = ZipFile.OpenRead(Create(Deb("arm64", fileArchitecture: "amd64"), "linux"));

			Assert.Equal("toppos-kiosk_4.0.3_amd64.deb", Assert.Single(JsonDocument.Parse(Read(zip, "release-info.json")).RootElement.GetProperty("files").EnumerateArray()).GetProperty("fileName").GetString());
			Assert.Equal("arm64", JsonDocument.Parse(Read(zip, "release-info.json")).RootElement.GetProperty("arch").GetString());
		}

		/// <summary>Oštećena dužina ar člana (negativna, nije broj, duža od paketa): jasna greška, bez petlje i velike alokacije.</summary>
		[Theory]
		[InlineData("-60")]
		[InlineData("abc")]
		[InlineData("999999999")]
		public void Corrupt_ar_member_size_is_refused(string size)
		{
			byte[] deb = File.ReadAllBytes(Deb());
			// Prvi član (debian-binary) počinje posle "!<arch>\n"; polje dužine je na bajtovima 48-57 zaglavlja.
			Encoding.ASCII.GetBytes(size.PadRight(10)).CopyTo(deb, 8 + 48);

			Assert.Throws<InvalidDataException>(() => DebControlReader.ReadField(new MemoryStream(deb), "Architecture"));
		}

		[Fact]
		public void Unknown_deb_architecture_is_refused()
			=> Assert.Throws<InvalidOperationException>(() => Create(Deb("i386"), "linux"));

		[Fact]
		public void Manifest_signature_covers_prefix_and_exact_manifest_bytes()
		{
			using var zip = ZipFile.OpenRead(Create(Deb(), "linux"));
			byte[] manifest = Read(zip, "release-info.json");
			byte[] signature = Read(zip, "release-info.sig");

			byte[] signed = [.. "Paketomat package manifest v1\n"u8, .. manifest];
			Assert.True(_key.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
			Assert.False(_key.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
		}

		[Fact]
		public void Changed_installer_fails_verification()
		{
			string zip = Create(Deb(), "linux");
			using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update)) {
				archive.GetEntry("toppos-kiosk_4.0.3_amd64.deb")!.Delete();
				var entry = archive.CreateEntry("toppos-kiosk_4.0.3_amd64.deb");
				using var stream = entry.Open();
				stream.Write("!<arch>\nizmenjeno"u8);	// i bez control.tar.gz: arch se ne može potvrditi
			}

			Assert.NotEmpty(ReleasePackageVerifier.Verify(zip, _key, "linux"));
		}

		[Fact]
		public void Wrong_key_fails_verification()
		{
			using var other = RSA.Create(2048);
			Assert.Contains("Potpis manifesta nije ispravan.", ReleasePackageVerifier.Verify(Create(Deb(), "linux"), other, "linux"));
		}

		[Fact]
		public void Platform_mismatch_and_wrong_installer_type_fail()
		{
			Assert.NotEmpty(ReleasePackageVerifier.Verify(Create(Deb(), "linux"), _key, "windows"));
			Assert.NotEmpty(ReleasePackageVerifier.Verify(Create(Exe(), "windows"), _key, "linux"));
			Assert.Throws<InvalidOperationException>(() => Create(Exe(), "linux"));
		}

		[Fact]
		public void Install_type_must_match_platform()
		{
			string zip = Path.Combine(_dir.FullName, "x.zip");
			var spec = new ReleasePackageSpec("4.0.3", "linux", Deb(), "exe", DateTimeOffset.UtcNow, null, null, []);

			Assert.Throws<InvalidOperationException>(() => ReleasePackage.Create(spec, _key, zip));
		}

		/// <summary>
		/// Potpisan, ali nedosledan manifest (Agent ga odbija): pogrešan install.type, installer.hash različit od fajla; arch
		/// različit od .deb-a ili bez njega (provera izdanja).
		/// </summary>
		[Theory]
		[InlineData("install.type")]
		[InlineData("installer.hash")]
		[InlineData("arch")]
		[InlineData("bez arch")]
		public void Signed_but_inconsistent_manifest_fails(string field)
		{
			string zip = Create(Deb(), "linux");
			using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update)) {
				var manifest = System.Text.Json.Nodes.JsonNode.Parse(Read(archive, "release-info.json"))!;
				if (field == "install.type") {
					manifest["install"]!["type"] = "exe";
				}
				else if (field == "arch") {
					manifest["arch"] = "arm64";
				}
				else if (field == "bez arch") {
					manifest.AsObject().Remove("arch");
				}
				else {
					manifest["installer"]!["hash"] = new string('0', 64);
				}
				byte[] bytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
				Replace(archive, "release-info.json", bytes);
				Replace(archive, "release-info.sig", ReleasePackage.SignManifest(bytes, _key));
			}

			var errors = ReleasePackageVerifier.Verify(zip, _key, "linux");
			Assert.Single(errors);
			Assert.Contains(field.EndsWith("arch", StringComparison.Ordinal) ? "arch " : field, errors[0], StringComparison.Ordinal);
		}

		[Fact]
		public void Manifest_over_agent_limit_is_refused()
		{
			var changes = Enumerable.Repeat(new string('x', 1000), 1100).ToList();	// > 1 MiB
			var spec = new ReleasePackageSpec("4.0.3", "linux", Deb(), "deb", DateTimeOffset.UtcNow, null, null, changes);

			Assert.Throws<InvalidOperationException>(() => ReleasePackage.Create(spec, _key, Path.Combine(_dir.FullName, "x.zip")));
		}

		[Theory]
		[InlineData("4.0.3", true)]
		[InlineData("4.0.0-proba", true)]
		[InlineData("4.0.0-", false)]
		[InlineData("4.0_1", false)]
		[InlineData("dev-202611291045-1a2b3c4", false)]
		public void Release_label_must_be_a_debian_version_for_deb(string label, bool valid)
			=> Assert.Equal(valid, ReleaseLabel.IsDebianVersion(label));

		private static void Replace(ZipArchive archive, string name, byte[] content)
		{
			archive.GetEntry(name)!.Delete();
			using var stream = archive.CreateEntry(name).Open();
			stream.Write(content);
		}

		[Theory]
		[InlineData("4.0.0-202611291045-1a2b3c4-dirty-x")]
		[InlineData("4.0/3")]
		public void Invalid_version_is_refused(string version)
			=> Assert.Throws<InvalidOperationException>(() => Create(Deb(), "linux", version));

		[Fact]
		public void Key_is_read_from_openssl_pem()
		{
			string pem = Path.Combine(_dir.FullName, "signing.key");
			File.WriteAllText(pem, _key.ExportRSAPrivateKeyPem());	// openssl genrsa (1.1) piše PKCS#1; 3.x PKCS#8
			using var loaded = ReleasePackage.LoadKey(pem);
			string pkcs8 = Path.Combine(_dir.FullName, "signing8.key");
			File.WriteAllText(pkcs8, _key.ExportPkcs8PrivateKeyPem());
			using var loaded8 = ReleasePackage.LoadKey(pkcs8);

			Assert.Equal(_key.ExportSubjectPublicKeyInfo(), loaded.ExportSubjectPublicKeyInfo());
			Assert.Equal(_key.ExportSubjectPublicKeyInfo(), loaded8.ExportSubjectPublicKeyInfo());
		}

		private static byte[] Read(ZipArchive zip, string name)
		{
			using var stream = zip.GetEntry(name)!.Open();
			using var buffer = new MemoryStream();
			stream.CopyTo(buffer);
			return buffer.ToArray();
		}
	}
}