using System.Formats.Tar;
using System.Text;
using TopPos.Release.Deb;
using Xunit;

namespace TopPos.Release.Tests
{
	/// <summary>.deb kiosk-a iz lažnog stage foldera publish.sh-a, pročitan čitačem nezavisnim od pisača.</summary>
	public sealed class KioskDebPackageTests : IDisposable
	{
		private readonly DirectoryInfo _stage = Directory.CreateTempSubdirectory("toppos-release-stage-");
		private static readonly DateTimeOffset __timestamp = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

		public KioskDebPackageTests()
		{
			Write("app/paketomat.ver", "4.0.3\n");
			Write("app/TopPos.Kiosk", "ELF");
			Write("app/kiosk-session.sh", "#!/bin/sh\n");
			Write("app/detect.sh", "#!/usr/bin/env bash\n");
			Write("app/libSkiaSharp.so", "so");
			Write("app/Languages/sr/sr.lang", "Šifra");
			Write("install.sh", "#!/usr/bin/env bash\n");
			Write("uninstall.sh", "#!/usr/bin/env bash\n");
			Write("boot-mode.sh", "#!/bin/sh\n");
			Write("podesi-kiosk.sh", "#!/bin/sh\n");
			Write("toppos-kiosk.service", "[Unit]\n");
			Write("serilog.json", "{}");
			Write("paketi.txt", "# komentar\ncage\nseatd\n\nprocps\n");
		}

		public void Dispose() => _stage.Delete(recursive: true);

		private void Write(string relative, string content)
		{
			string path = Path.Combine(_stage.FullName, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, content);
		}

		private byte[] Build()
		{
			using var output = new MemoryStream();
			DebPackageBuilder.Write(output, KioskDebPackage.Create(_stage.FullName, "amd64", __timestamp));
			return output.ToArray();
		}

		[Fact]
		public void Package_has_the_three_members_in_order()
			=> Assert.Equal(["debian-binary", "control.tar.gz", "data.tar.gz"], DebReader.ReadMembers(Build()).Select(m => m.Name));

		[Fact]
		public void Control_names_the_release_label_and_dependencies()
		{
			string control = DebReader.ReadControl(Build()).Single(e => e.Name == "./control").Text;

			Assert.Contains("Package: toppos-kiosk\n", control);
			Assert.Contains("Version: 4.0.3\n", control);
			Assert.Contains("Architecture: amd64\n", control);
			Assert.Contains("Depends: cage, seatd, procps, libicu76 | libicu74 | libicu72\n", control);
			Assert.DoesNotContain("komentar", control);
		}

		[Fact]
		public void Postinst_runs_install_sh_from_the_package_and_is_executable()
		{
			var postinst = DebReader.ReadControl(Build()).Single(e => e.Name == "./postinst");

			Assert.Equal(DebModes.Executable, postinst.Mode);
			Assert.Contains("/usr/lib/toppos-kiosk/paket/install.sh --deb", postinst.Text);
			Assert.DoesNotContain("\r", postinst.Text);
		}

		/// <summary>Neuspeh install.sh ne ostavlja paket polupodešen (svaki kasniji apt bi ga ponovo podešavao): poruka i izlaz 0.</summary>
		[Fact]
		public void Postinst_reports_install_sh_failure_and_still_exits_0()
		{
			string postinst = DebReader.ReadControl(Build()).Single(e => e.Name == "./postinst").Text;

			Assert.Contains("\t\tif ! /usr/lib/toppos-kiosk/paket/install.sh --deb; then\n", postinst);
			Assert.Contains("instalacija izdanja nije uspela", postinst);
			Assert.DoesNotContain("exit 1", postinst);
			Assert.EndsWith("esac\nexit 0\n", postinst);
		}

		[Fact]
		public void Release_is_unpacked_into_the_package_directory_owned_by_root_with_modes()
		{
			var data = DebReader.ReadData(Build());

			Assert.All(data, e => Assert.Equal((0, 0, "root", "root", TarEntryFormat.Ustar), (e.Uid, e.Gid, e.UserName, e.GroupName, e.Format)));
			var files = data.Where(e => e.Type == TarEntryType.RegularFile).ToDictionary(e => e.Name, e => e.Mode);
			Assert.Equal(DebModes.Executable, files["./usr/lib/toppos-kiosk/paket/install.sh"]);
			Assert.Equal(DebModes.Executable, files["./usr/lib/toppos-kiosk/paket/uninstall.sh"]);
			Assert.Equal(DebModes.Executable, files["./usr/lib/toppos-kiosk/paket/app/TopPos.Kiosk"]);
			Assert.Equal(DebModes.Executable, files["./usr/lib/toppos-kiosk/paket/app/kiosk-session.sh"]);
			Assert.Equal(DebModes.Executable, files["./usr/lib/toppos-kiosk/paket/app/detect.sh"]);
			Assert.Equal(DebModes.Regular, files["./usr/lib/toppos-kiosk/paket/app/libSkiaSharp.so"]);
			Assert.Equal(DebModes.Regular, files["./usr/lib/toppos-kiosk/paket/paketi.txt"]);
			Assert.Equal("Šifra", Encoding.UTF8.GetString(data.Single(e => e.Name == "./usr/lib/toppos-kiosk/paket/app/Languages/sr/sr.lang").Data));
			// Roditelj pre deteta, i folderi koje sistem već ima.
			var names = data.Select(e => e.Name).ToList();
			Assert.True(names.IndexOf("./usr/") < names.IndexOf("./usr/lib/toppos-kiosk/paket/"));
		}

		[Fact]
		public void Same_input_gives_the_same_bytes() => Assert.Equal(Build(), Build());

		[Theory]
		[InlineData("../x")]
		[InlineData("4.0.0-a-veoma-duga-oznaka-izdanja-preko-32")]
		[InlineData("")]
		public void Invalid_release_label_is_refused(string label)
		{
			Write("app/paketomat.ver", label);
			Assert.Throws<InvalidOperationException>(() => KioskDebPackage.Create(_stage.FullName, "amd64", __timestamp));
		}

		[Fact]
		public void Missing_executable_is_refused()
		{
			File.Delete(Path.Combine(_stage.FullName, "install.sh"));
			Assert.Throws<InvalidOperationException>(() => KioskDebPackage.Create(_stage.FullName, "amd64", __timestamp));
		}

		[Fact]
		public void File_name_follows_dpkg_convention()
			=> Assert.Equal("toppos-kiosk_4.0.3_amd64.deb", DebPackageBuilder.FileNameFor(KioskDebPackage.Create(_stage.FullName, "amd64", __timestamp).Control));

		private (string Control, string Postinst) BuildProbe(ProbeFault fault)
		{
			Write("app/paketomat.ver", "4.0.0-proba3-postinst\n");
			using var output = new MemoryStream();
			DebPackageBuilder.Write(output, KioskDebPackage.Create(_stage.FullName, "amd64", __timestamp, fault));
			var control = DebReader.ReadControl(output.ToArray());
			return (control.Single(e => e.Name == "./control").Text, control.Single(e => e.Name == "./postinst").Text);
		}

		[Fact]
		public void Probe_fault_is_refused_for_a_label_without_proba()
			=> Assert.Throws<InvalidOperationException>(() => KioskDebPackage.Create(_stage.FullName, "amd64", __timestamp, ProbeFault.PostinstFails));

		[Fact]
		public void Probe_missing_dependency_is_added_to_depends()
		{
			var (control, postinst) = BuildProbe(ProbeFault.MissingDependency);

			Assert.Contains("Depends: cage, seatd, procps, libicu76 | libicu74 | libicu72, toppos-ne-postoji\n", control);
			Assert.DoesNotContain("exit 1", postinst);
		}

		[Fact]
		public void Probe_postinst_fails_before_install_sh()
		{
			var (_, postinst) = BuildProbe(ProbeFault.PostinstFails);

			Assert.True(postinst.IndexOf("exit 1", StringComparison.Ordinal) < postinst.IndexOf("install.sh --deb", StringComparison.Ordinal));
		}

		[Fact]
		public void Probe_slow_postinst_sleeps_then_runs_install_sh()
		{
			var (control, postinst) = BuildProbe(ProbeFault.PostinstSlow);

			Assert.True(postinst.IndexOf("sleep 120", StringComparison.Ordinal) < postinst.IndexOf("install.sh --deb", StringComparison.Ordinal));
			Assert.DoesNotContain("exit 1", postinst);
			Assert.DoesNotContain(KioskDebPackage.MissingDependency, control);
		}

		[Fact]
		public void Without_fault_postinst_has_no_probe_lines()
		{
			var (control, postinst) = BuildProbe(ProbeFault.None);

			Assert.DoesNotContain("PROBA", postinst);
			Assert.DoesNotContain(KioskDebPackage.MissingDependency, control);
		}
	}
}