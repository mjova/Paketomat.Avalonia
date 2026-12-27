namespace TopPos.DeviceDiscovery
{
	internal static class SerialDevicePath
	{
		/// <summary>
		/// Krajnji cilj simboličkog linka (npr. by-id → /dev/ttyUSB0), da se isti uređaj pod dva imena prepozna kao jedan.
		/// Port koji nije link, ne postoji ili nije dostupan vraća se kakav jeste.
		/// </summary>
		internal static string Resolve(string port)
		{
			try {
				return File.ResolveLinkTarget(port, returnFinalTarget: true)?.FullName ?? port;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
				return port;
			}
		}
	}
}