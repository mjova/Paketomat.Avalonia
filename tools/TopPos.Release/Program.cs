using System.Globalization;
using System.Security.Cryptography;
using TopPos.Release;
using TopPos.Release.Deb;

// Poziva ga deploy/build-release.ps1. Tri komande:
//   deb     --stage <publish.sh stage> --out <folder> [--arch amd64|arm64] [--proba-kvar zavisnost|postinst|sporo]
//   package --platform windows|linux --installer <fajl> --version <oznaka> --key <privatni.pem> --out <zip>
//           [--install-type exe|deb] [--git-commit <id>] [--git-branch <grana>] [--changes <fajl, red po promeni>]
//   verify  --zip <zip> --public-key <javni.pem> --platform windows|linux

if (args.Length == 0) {
	return Usage();
}
string command = args[0];
var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (int i = 1; i < args.Length; i++) {
	if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length) {
		Console.Error.WriteLine($"Neispravan argument: {args[i]}");
		return Usage();
	}
	options[args[i][2..]] = args[++i];
}

try {
	switch (command) {
		case "deb": {
			string stage = Required("stage");
			string output = Required("out");
			// Jedno vreme za sve unose, na sekundu: paket od istog ulaza je isti niz bajtova.
			var timestamp = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
			var fault = options.GetValueOrDefault("proba-kvar") switch {
				null => ProbeFault.None,
				"zavisnost" => ProbeFault.MissingDependency,
				"postinst" => ProbeFault.PostinstFails,
				"sporo" => ProbeFault.PostinstSlow,
				var other => throw new InvalidOperationException($"Nepoznat --proba-kvar: '{other}' (zavisnost, postinst, sporo)."),
			};
			var spec = KioskDebPackage.Create(stage, options.GetValueOrDefault("arch", "amd64"), timestamp, fault);
			if (fault != ProbeFault.None) {
				Console.Error.WriteLine($"PROBA: paket sa namernim kvarom {fault} - samo za probnu mašinu.");
			}
			Directory.CreateDirectory(output);
			string target = Path.Combine(output, DebPackageBuilder.FileNameFor(spec.Control));
			DebPackageBuilder.WriteToFile(target, spec);
			Console.WriteLine(target);
			Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture, "Paket: {0} ({1:0.0} MB, {2} fajlova, Installed-Size {3} KiB)",
													target, new FileInfo(target).Length / (1024.0 * 1024.0), spec.Payload.Count,
													DebPackageBuilder.InstalledSizeKb(spec.Payload)));
			return 0;
		}
		case "package": {
			string platform = Required("platform");
			var changes = options.TryGetValue("changes", out var changesFile) && File.Exists(changesFile)
							? File.ReadAllLines(changesFile).Where(l => l.Length > 0).ToList()
							: [];
			var spec = new ReleasePackageSpec(Required("version"), platform, Required("installer"),
												options.GetValueOrDefault("install-type", platform == "linux" ? "deb" : "exe"),
												DateTimeOffset.UtcNow, options.GetValueOrDefault("git-commit"), options.GetValueOrDefault("git-branch"),
												changes);
			using var key = ReleasePackage.LoadKey(Required("key"));
			string zip = Required("out");
			ReleasePackage.Create(spec, key, zip);
			Console.WriteLine(zip);
			return 0;
		}
		case "verify": {
			using var publicKey = RSA.Create();
			publicKey.ImportFromPem(File.ReadAllText(Required("public-key")));
			var errors = ReleasePackageVerifier.Verify(Required("zip"), publicKey, Required("platform"));
			foreach (var error in errors) {
				Console.Error.WriteLine($"GREŠKA: {error}");
			}
			Console.WriteLine(errors.Count == 0 ? "Paket je ispravan." : "Paket NIJE ispravan.");
			return errors.Count == 0 ? 0 : 1;
		}
		default:
			return Usage();
	}
}
catch (Exception ex) {
	Console.Error.WriteLine($"GREŠKA: {ex.Message}");
	return 1;
}

string Required(string name) => options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
									? value
									: throw new InvalidOperationException($"Obavezan prekidač --{name} nije zadat.");

static int Usage()
{
	Console.Error.WriteLine("""
		TopPos.Release deb     --stage <dir> --out <dir> [--arch amd64|arm64] [--proba-kvar zavisnost|postinst|sporo]
		TopPos.Release package --platform windows|linux --installer <fajl> --version <oznaka> --key <privatni.pem> --out <zip>
		                       [--install-type exe|deb] [--git-commit <id>] [--git-branch <grana>] [--changes <fajl>]
		TopPos.Release verify  --zip <zip> --public-key <javni.pem> --platform windows|linux
		""");
	return 2;
}