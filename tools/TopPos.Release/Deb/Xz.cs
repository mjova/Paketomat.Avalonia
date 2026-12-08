using System.Diagnostics;

namespace TopPos.Release.Deb
{
	/// <summary>
	/// xz kompresija člana <c>data.tar</c> (odluka korisnika 8.12.2026: paket kioska je sa gzip-om ~52 MB, sa xz-om ~37 MB;
	/// <c>dpkg</c> i apt na Debianu 12/13 ga čitaju, a Agent paket ne raspakuje sam). .NET nema xz, pa radi program
	/// <c>xz</c>: xz-utils na Linuxu, Git for Windows na Windows-u, ili putanja iz <c>TOPPOS_XZ</c>. Jedna nit i stalna
	/// podešavanja: isti ulaz daje iste bajtove (uz istu verziju xz-a).
	/// </summary>
	public static class Xz
	{
		public const string ProgramVariable = "TOPPOS_XZ";

		private static readonly Lazy<string> __program = new(Locate);

		public static byte[] Compress(byte[] data) => Run(["--compress", "--format=xz", "--check=crc64", "-6", "--threads=1", "--stdout"], data);

		public static byte[] Decompress(byte[] data) => Run(["--decompress", "--format=xz", "--stdout"], data);

		private static byte[] Run(IReadOnlyList<string> arguments, byte[] input)
		{
			var start = new ProcessStartInfo(__program.Value) {
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
			};
			foreach (var argument in arguments) {
				start.ArgumentList.Add(argument);
			}
			using var process = Process.Start(start) ?? throw new InvalidOperationException($"xz ({start.FileName}) nije pokrenut.");
			using var output = new MemoryStream();
			// Izlaz i greške se čitaju dok se ulaz piše: inače bi pun bafer izlaza zaustavio xz, a on pisanje ulaza.
			var outputCopy = process.StandardOutput.BaseStream.CopyToAsync(output);
			var errors = process.StandardError.ReadToEndAsync();
			process.StandardInput.BaseStream.Write(input);
			process.StandardInput.Close();
			outputCopy.GetAwaiter().GetResult();
			string message = errors.GetAwaiter().GetResult();
			process.WaitForExit();
			if (process.ExitCode != 0) {
				throw new InvalidOperationException($"xz ({start.FileName}) je izašao sa {process.ExitCode}: {message.Trim()}");
			}
			return output.ToArray();
		}

		private static string Locate()
		{
			if (Environment.GetEnvironmentVariable(ProgramVariable) is { Length: > 0 } configured) {
				return File.Exists(configured) ? configured : throw new InvalidOperationException($"{ProgramVariable}={configured}: fajl ne postoji.");
			}
			string name = OperatingSystem.IsWindows() ? "xz.exe" : "xz";
			var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
			if (path.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists) is { } found) {
				return found;
			}
			// Git for Windows: na PATH-u je obično samo Git\cmd, a xz je u Git\ucrt64\bin (ranije mingw64\bin) ili Git\usr\bin.
			if (OperatingSystem.IsWindows()) {
				var candidates = path.Where(directory => File.Exists(Path.Combine(directory, "git.exe")))
									 .Select(directory => Path.GetDirectoryName(Path.GetFullPath(directory).TrimEnd('\\', '/')))
									 .OfType<string>()
									 .SelectMany(git => new[] { @"ucrt64\bin", @"mingw64\bin", @"usr\bin" }.Select(sub => Path.Combine(git, sub, name)));
				if (candidates.FirstOrDefault(File.Exists) is { } fromGit) {
					return fromGit;
				}
			}
			throw new InvalidOperationException($"Nema programa xz: na Linuxu sudo apt-get install xz-utils, na Windows-u Git for Windows, ili {ProgramVariable}=<putanja>.");
		}
	}
}
