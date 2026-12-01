using System.Runtime.Versioning;

namespace TopPos.Platform.Windows
{
	/// <summary>Zamena sadržaja fajla preko privremenog fajla u istom folderu (<see cref="File.Replace(string, string, string?)"/>).</summary>
	[SupportedOSPlatform("windows")]
	internal static class WindowsAtomicFile
	{
		public static void Replace(string path, byte[] content)
		{
			if (new FileInfo(path).LinkTarget != null) {
				throw new IOException($"{path} je simbolička veza; ne menja se.");
			}
			string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
			try {
				using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					stream.Write(content);
					stream.Flush(flushToDisk: true);
				}
				File.Replace(temporary, path, destinationBackupFileName: null);
			}
			catch {
				File.Delete(temporary);
				throw;
			}
		}
	}
}