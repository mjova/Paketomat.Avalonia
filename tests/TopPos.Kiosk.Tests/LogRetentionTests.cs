using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>v4: logovi stariji od 90 dana se brišu pri pokretanju — i fajlovi prethodnih izdanja i ECR, ništa drugo.</summary>
	public sealed class LogRetentionTests : IDisposable
	{
		private static readonly DateTime __now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
		private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("toppos-log-retention-");

		public void Dispose() => _dir.Delete(recursive: true);

		private string File(string relativePath, int ageDays)
		{
			string path = Path.Combine(_dir.FullName, relativePath);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			System.IO.File.WriteAllText(path, "log");
			System.IO.File.SetLastWriteTimeUtc(path, __now.AddDays(-ageDays));
			return path;
		}

		[Fact]
		public void Deletes_logs_older_than_90_days_including_previous_releases_and_ecr()
		{
			string oldRelease = File("log-1117-d43edd1a2573580e-20260801.txt", 91);
			string oldEcr = File(Path.Combine("ECR", "std_log_2026-08-01.log"), 91);
			string recent = File("log-1117-2e1fbefd853ed5db-20261128.txt", 89);
			string recentEcr = File(Path.Combine("ECR", "det_log_2026-11-28.log"), 1);

			var (deleted, errors) = LogRetention.DeleteOld(_dir.FullName, __now);

			Assert.Equal(2, deleted);
			Assert.Empty(errors);
			Assert.False(System.IO.File.Exists(oldRelease));
			Assert.False(System.IO.File.Exists(oldEcr));
			Assert.True(System.IO.File.Exists(recent));
			Assert.True(System.IO.File.Exists(recentEcr));
		}

		[Fact]
		public void Only_names_written_by_kiosk_and_ecr_are_deleted()
		{
			string[] deleted = [
				File("log-nepodesen-unknown-20260801.txt", 91),
				File("log-1117-d43edd1a2573580e-20260801_001.txt", 91),
				File("log-1117-3c4d5e6f7a-dirty-20260801.txt", 91),
				File(Path.Combine("ECR", "det_log_2026-08-01.log"), 91),
			];
			string[] kept = [
				File("status.lock", 400),
				File("log-servisna-proba.txt", 400),
				File("log-servis-20260801.txt", 400),
				File("log-1117-servis-20260801.txt", 400),
				File("log-1117-x-20260801.txt.bak", 400),
				File(Path.Combine("ECR", "terminal-audit.log"), 400),
				File(Path.Combine("ECR", "std_log_2026-08-01.log.old"), 400),
				File(Path.Combine("arhiva", "log-1117-x-20250101.txt"), 400),
				File(Path.Combine("ECR", "arhiva", "std_log_2025-01-01.log"), 400),
			];

			var (count, _) = LogRetention.DeleteOld(_dir.FullName, __now);

			Assert.Equal(deleted.Length, count);
			Assert.All(deleted, path => Assert.False(System.IO.File.Exists(path)));
			Assert.All(kept, path => Assert.True(System.IO.File.Exists(path)));
		}

		/// <summary>ECR kao link na drugi folder: brisanje ne izlazi iz foldera logova (Windows junction se ne proverava).</summary>
		[LinuxFact]
		public void Ecr_folder_that_is_a_link_is_skipped()
		{
			string outside = Path.Combine(_dir.FullName, "drugi");
			string outsideLog = File(Path.Combine("drugi", "std_log_2026-08-01.log"), 91);
			string logs = Path.Combine(_dir.FullName, "logs");
			Directory.CreateDirectory(logs);
			Directory.CreateSymbolicLink(Path.Combine(logs, "ECR"), outside);

			var (count, errors) = LogRetention.DeleteOld(logs, __now);

			Assert.Equal(0, count);
			Assert.True(System.IO.File.Exists(outsideLog));
			Assert.Single(errors);
		}

		[LinuxFact]
		public void Log_file_that_is_a_link_is_skipped()
		{
			string target = File("cilj.txt", 91);
			string link = Path.Combine(_dir.FullName, "log-1117-d43edd1a2573580e-20260801.txt");
			System.IO.File.CreateSymbolicLink(link, target);
			System.IO.File.SetLastWriteTimeUtc(target, __now.AddDays(-91));

			var (count, _) = LogRetention.DeleteOld(_dir.FullName, __now);

			Assert.Equal(0, count);
			Assert.True(System.IO.File.Exists(link));
		}

		[Fact]
		public void Missing_log_directory_is_not_an_error()
		{
			var (deleted, errors) = LogRetention.DeleteOld(Path.Combine(_dir.FullName, "nema"), __now);

			Assert.Equal(0, deleted);
			Assert.Empty(errors);
		}
	}
}