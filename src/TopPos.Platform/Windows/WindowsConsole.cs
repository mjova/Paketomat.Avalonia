using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TopPos.Platform.Windows
{
	/// <summary>Kiosk je <c>WinExe</c> (bez konzole); režim bez UI-a (<c>--detect</c>) piše u konzolu iz koje je pokrenut.</summary>
	[SupportedOSPlatform("windows")]
	internal static partial class WindowsConsole
	{
		private const int __attachParentProcess = -1;
		private const int __stdOutputHandle = -11;
		private const uint __fileTypeUnknown = 0;

		/// <summary>
		/// Pre prvog pristupa <see cref="Console"/>-u. Preusmeren izlaz (podproces, <c>&gt; fajl</c>) ima važeću ručku i ostaje kakav je;
		/// WinExe pokrenut iz konzole je nema (<see cref="Console.IsOutputRedirected"/> bi tada tvrdio da je preusmeren).
		/// </summary>
		public static void AttachToParent()
		{
			IntPtr output = GetStdHandle(__stdOutputHandle);
			if (output == IntPtr.Zero || output == new IntPtr(-1) || GetFileType(output) == __fileTypeUnknown) {
				AttachConsole(__attachParentProcess);
			}
		}

		[LibraryImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool AttachConsole(int processId);

		[LibraryImport("kernel32.dll", SetLastError = true)]
		private static partial IntPtr GetStdHandle(int standardHandle);

		[LibraryImport("kernel32.dll", SetLastError = true)]
		private static partial uint GetFileType(IntPtr file);
	}
}