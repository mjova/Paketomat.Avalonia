using TopPos.Release.Deb;

namespace TopPos.Release
{
	/// <summary>
	/// Namerni kvar paketa za E2E Agenta (4c na Kiosk4, 29.11.2026): samo za oznaku sa „proba“, nikad u zvaničnom izdanju.
	/// </summary>
	public enum ProbeFault
	{
		None,
		/// <summary><c>Depends</c> na paket koji ne postoji: apt pada pre raspakivanja.</summary>
		MissingDependency,
		/// <summary><c>postinst configure</c> izlazi sa 1 pre <c>install.sh</c>: paket ostaje half-configured, <c>/opt</c> netaknut.</summary>
		PostinstFails,
		/// <summary><c>postinst configure</c> prvo spava 120 s, pa radi normalno (restart Agenta usred apt-a).</summary>
		PostinstSlow,
	}

	/// <summary>
	/// <c>.deb</c> kiosk-a kao <b>omotač</b> (odluka korisnika 29.11.2026): paket nosi izdanje iz <c>publish.sh</c>
	/// (<c>app/</c>, <c>install.sh</c>, servis, skripte) u <see cref="PackageDirectory"/>, a <c>postinst</c> ga instalira
	/// sa <c>install.sh --deb</c> — kao ručna instalacija: <c>/opt/toppos-kiosk/releases/&lt;oznaka&gt;</c>, <c>current</c>,
	/// brava i čišćenje. dpkg zato ne briše stara izdanja (vraćanje promenom linka, snimci Agenta), a zavisnosti
	/// (<c>paketi.txt</c>, ICU) rešava apt iz <c>Depends</c>, i bez mreže sa ISO-a.
	/// </summary>
	public static class KioskDebPackage
	{
		public const string PackageName = "toppos-kiosk";

		/// <summary>Gde dpkg raspakuje izdanje; pri nadogradnji ga zamenjuje novim, a instalirana izdanja ostaju.</summary>
		public const string PackageDirectory = "usr/lib/toppos-kiosk/paket";

		public const string Maintainer = "TPSX d.o.o <noreply@tpsx.rs>";

		/// <summary>ICU (globalizacija .NET-a), ime zavisi od izdanja distribucije (install.sh ga bira iz apt-a).</summary>
		public const string IcuDependency = "libicu76 | libicu74 | libicu72";

		/// <summary>Paket koji ne postoji (<see cref="ProbeFault.MissingDependency"/>).</summary>
		public const string MissingDependency = "toppos-ne-postoji";

		/// <summary>Izvršni fajlovi u izdanju (putanje u odnosu na stage folder).</summary>
		private static readonly string[] __executables = [
			"install.sh", "uninstall.sh", "boot-mode.sh", "podesi-kiosk.sh", "app/TopPos.Kiosk", "app/kiosk-session.sh", "app/detect.sh", "app/createdump",
		];

		/// <summary>
		/// Paket iz stage foldera <c>publish.sh</c>-a. Verzija paketa je oznaka izdanja iz <c>app/paketomat.ver</c>: ista
		/// vrednost je u manifestu i u inventaru, pa je server poredi kao tekst.
		/// </summary>
		public static DebPackageSpec Create(string stage, string architecture, DateTimeOffset timestamp, ProbeFault fault = ProbeFault.None)
		{
			string label = ReadLabel(stage);
			if (fault != ProbeFault.None && !label.Contains("proba", StringComparison.Ordinal)) {
				throw new InvalidOperationException($"Namerni kvar ({fault}) samo za probnu oznaku (sa „proba“), ne za '{label}'.");
			}
			var dependencies = Dependencies(stage).ToList();
			if (fault == ProbeFault.MissingDependency) {
				dependencies.Add(MissingDependency);
			}
			var control = new DebControl {
				Package = PackageName,
				Version = label,
				Architecture = architecture,
				Maintainer = Maintainer,
				Synopsis = "TopPos kiosk paketomata",
				Description = "Kiosk paketomata (cage, systemd servis toppos-kiosk). Paket nosi izdanje, a instalira ga\n" +
								"install.sh u /opt/toppos-kiosk/releases (aktivno: /opt/toppos-kiosk/current).",
				Section = "misc",
				Depends = dependencies,
			};
			return new DebPackageSpec(control, Payload(stage), MaintainerScripts(fault), timestamp);
		}

		public static string ReadLabel(string stage)
		{
			string file = Path.Combine(stage, "app", "paketomat.ver");
			if (!File.Exists(file)) {
				throw new InvalidOperationException($"Nema {file} (stage iz publish.sh).");
			}
			string label = File.ReadAllText(file).Trim();
			if (!ReleaseLabel.IsValid(label)) {
				throw new InvalidOperationException($"Neispravna oznaka izdanja u {file}: '{label}'.");
			}
			if (!ReleaseLabel.IsDebianVersion(label)) {
				throw new InvalidOperationException($"Oznaka izdanja '{label}' nije ispravna Debian verzija (počinje cifrom, bez '_', ne završava se crticom).");
			}
			return label;
		}

		/// <summary>Paketi iz <c>paketi.txt</c> (jedan po redu, # = komentar) i ICU.</summary>
		public static IReadOnlyList<string> Dependencies(string stage)
		{
			string file = Path.Combine(stage, "paketi.txt");
			if (!File.Exists(file)) {
				throw new InvalidOperationException($"Nema {file} (stage iz publish.sh).");
			}
			var packages = File.ReadAllLines(file)
							.Select(l => l.Trim())
							.Where(l => l.Length > 0 && !l.StartsWith('#'))
							.ToList();
			packages.Add(IcuDependency);
			return packages;
		}

		public static IReadOnlyList<DebFile> Payload(string stage)
		{
			string root = Path.GetFullPath(stage);
			var files = new List<DebFile>();
			foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
				string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
				var mode = __executables.Contains(relative, StringComparer.Ordinal) ? DebModes.Executable : DebModes.Regular;
				files.Add(new DebFile($"{PackageDirectory}/{relative}", DebContent.FromFile(path), mode));
			}
			foreach (var executable in __executables.Where(e => e != "app/createdump")) {
				if (!files.Any(f => f.TargetPath == $"{PackageDirectory}/{executable}")) {
					throw new InvalidOperationException($"Stage nema {executable}.");
				}
			}
			return files;
		}

		/// <summary>
		/// <c>postinst</c>: pri <c>configure</c> izdanje instalira <c>install.sh --deb</c> (bez apt-get-a: zavisnosti je već
		/// rešio dpkg/apt). Neuspeh <c>install.sh</c>-a (npr. brava zauzeta, izlaz 3) se javlja na stderr, a postinst ipak
		/// izlazi sa 0 (dogovor sa Agentom 30.11.2026): polupodešen paket bi svaki kasniji apt posao (samonadogradnja Agenta,
		/// unattended-upgrades, ručni apt) ponovo podešavao i tako menjao <c>current</c> bez Agenta i snimka. Paket je tada
		/// raspakovan, a aktivno izdanje nepromenjeno: Agent posle apt-a poredi <c>current/paketomat.ver</c> sa oznakom i
		/// ponavlja sa <c>--reinstall</c>. Uklanjanje paketa ne briše instalirana izdanja; deinstalacija je
		/// <c>/opt/toppos-kiosk/uninstall.sh</c>.
		/// </summary>
		public static IReadOnlyList<DebFile> MaintainerScripts(ProbeFault fault = ProbeFault.None)
		{
			string probe = fault switch {
				ProbeFault.PostinstFails => "\t\techo \"toppos-kiosk: PROBA - postinst namerno pada pre install.sh\" >&2\n\t\texit 1\n",
				ProbeFault.PostinstSlow => "\t\techo \"toppos-kiosk: PROBA - postinst čeka 120 s pre install.sh\" >&2\n\t\tsleep 120\n",
				_ => "",
			};
			string postinst = "#!/bin/sh\n" +
								"# toppos-kiosk: paket je omotač izdanja; instalira ga install.sh (releases/<oznaka>, current, brava, čišćenje).\n" +
								"set -e\n" +
								"case \"$1\" in\n" +
								"\tconfigure)\n" +
								probe +
								"\t\tif ! /" + PackageDirectory + "/install.sh --deb; then\n" +
								"\t\t\techo \"toppos-kiosk: instalacija izdanja nije uspela (install.sh) - paket je raspakovan, aktivno izdanje\" \\\n" +
								"\t\t\t\t\"nije promenjeno (/opt/toppos-kiosk/current/paketomat.ver); ponoviti instalaciju.\" >&2\n" +
								"\t\tfi\n" +
								"\t\t;;\n" +
								"esac\n" +
								"exit 0\n";
			return [new DebFile("postinst", DebContent.FromBytes(System.Text.Encoding.UTF8.GetBytes(postinst)), DebModes.Executable)];
		}
	}
}