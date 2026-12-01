using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace TopPos.Platform.Linux
{
	/// <summary>
	/// Zamena sadržaja postojećeg fajla bez trenutka u kome je fajl prazan ili polovičan: privremeni fajl u istom folderu sa istim
	/// pravima, vlasnikom i grupom (npr. <c>root:toppos 640</c>), <c>fsync</c>, <c>rename</c> preko starog i <c>fsync</c> foldera.
	/// Simbolička veza i sve osim običnog fajla se odbijaju (<see cref="IOException"/>), da privilegovani upis ne prati link.
	/// </summary>
	[SupportedOSPlatform("linux")]
	internal static partial class LinuxAtomicFile
	{
		private const int __oRdOnly = 0, __oDirectory = 0x10000, __oCloexec = 0x80000;

		public static void Replace(string path, byte[] content)
		{
			var status = LinuxFileStatus.Get(path) ?? throw new FileNotFoundException($"Nema {path}.", path);
			if (status.Type != LinuxFileStatus.RegularFile) {
				throw new IOException($"{path} nije običan fajl (simbolička veza?); ne menja se.");
			}
			string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new IOException($"{path} nema folder.");
			string temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
			try {
				using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					File.SetUnixFileMode(stream.SafeFileHandle, (UnixFileMode) status.Permissions);
					if (fchown(stream.SafeFileHandle, status.Uid, status.Gid) != 0) {
						throw new IOException($"fchown({temporary}) nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
					}
					stream.Write(content);
					stream.Flush(flushToDisk: true);
				}
				File.Move(temporary, path, overwrite: true);	// rename(2): atomski
			}
			catch {
				File.Delete(temporary);
				throw;
			}
			SyncDirectory(directory);
		}

		/// <summary>Novi unos u folderu (rename) je trajan tek posle <c>fsync</c> foldera.</summary>
		private static void SyncDirectory(string directory)
		{
			int fd = open(directory, __oRdOnly | __oDirectory | __oCloexec);
			if (fd < 0) {
				throw new IOException($"open({directory}) nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
			}
			try {
				if (fsync(fd) != 0) {
					throw new IOException($"fsync({directory}) nije uspeo (errno {Marshal.GetLastPInvokeError()}).");
				}
			}
			finally {
				close(fd);
			}
		}

		[LibraryImport("libc", SetLastError = true)]
		private static partial int fchown(SafeFileHandle fd, uint owner, uint group);

		[LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
		private static partial int open(string path, int flags);

		[LibraryImport("libc", SetLastError = true)]
		private static partial int fsync(int fd);

		[LibraryImport("libc", SetLastError = true)]
		private static partial int close(int fd);
	}
}