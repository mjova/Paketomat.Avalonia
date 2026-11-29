using System.Text.RegularExpressions;

namespace TopPos.Kiosk
{
	/// <summary>
	/// v4: brisanje starih logova pri pokretanju (odluka korisnika 29.11.2026: 90 dana). Serilog čuva poslednjih N fajlova
	/// samo za tekuće ime, a ime sadrži oznaku paketomata i git hash — fajlovi prethodnih izdanja ostaju zauvek; ECR log
	/// (fajl po danu) se ne briše nikad. Isto u v2.
	/// </summary>
	public static partial class LogRetention
	{
		public static readonly TimeSpan MaxAge = TimeSpan.FromDays(90);

		/// <summary>
		/// Briše logove starije od <see cref="MaxAge"/> (poslednji upis). Samo imena koja prave pisači kiosk-a (Serilog iz
		/// <c>serilog.json</c>, ECR); link na mestu foldera <c>ECR</c> ili fajla se preskače, da brisanje ne izađe iz foldera
		/// logova. Fajl koji ne može da se obriše se preskače.
		/// </summary>
		/// <returns>Broj obrisanih fajlova i greške (ime i poruka).</returns>
		public static (int Deleted, IReadOnlyList<string> Errors) DeleteOld(string logDirectory, DateTime utcNow)
		{
			int deleted = 0;
			var errors = new List<string>();
			DateTime limit = utcNow - MaxAge;
			foreach (var (subfolder, name) in __logs) {
				var directory = new DirectoryInfo(Path.Combine(logDirectory, subfolder));
				if (!directory.Exists) {
					continue;
				}
				// Sam folder logova (IAppPaths) je folder kiosk-a i kad je link (npr. na drugi disk); podfolder ECR koji je link nije.
				if (subfolder.Length > 0 && directory.LinkTarget != null) {
					errors.Add($"{directory.FullName}: link, preskočeno");
					continue;
				}
				foreach (var file in directory.EnumerateFiles()) {
					try {
						if (name.IsMatch(file.Name) && file.LinkTarget == null && file.LastWriteTimeUtc < limit) {
							file.Delete();
							deleted++;
						}
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
						errors.Add($"{file.Name}: {ex.Message}");
					}
				}
			}
			return (deleted, errors);
		}

		// serilog.json: log-<oznaka>-<hash>-yyyyMMdd.txt (oznaka: LockerId ili nepodesen; Serilog dodaje _NNN kad deli fajl).
		// hash: poslednjih 16 znakova `git describe --abbrev=40 --dirty` (TopPos.Kiosk.Avalonia.csproj) ili „unknown“.
		[GeneratedRegex(@"^log-.+-([0-9a-f]{16}|[0-9a-f]{10}-dirty|unknown)-[0-9]{8}(_[0-9]{3,})?\.txt$", RegexOptions.CultureInvariant)]
		private static partial Regex KioskLogName();

		// EcrLog.Append: std_log_yyyy-MM-dd.log i det_log_yyyy-MM-dd.log.
		[GeneratedRegex(@"^(std|det)_log_[0-9]{4}-[0-9]{2}-[0-9]{2}\.log$", RegexOptions.CultureInvariant)]
		private static partial Regex EcrLogName();

		private static readonly (string Subfolder, Regex Name)[] __logs = [("", KioskLogName()), ("ECR", EcrLogName())];
	}
}