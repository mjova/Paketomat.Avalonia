using System.IO.Ports;
using System.Runtime.Versioning;

namespace TopPos.Platform.Windows
{
	/// <summary>COM portovi iz registra (<see cref="SerialPort.GetPortNames"/>), po broju.</summary>
	[SupportedOSPlatform("windows")]
	internal static class WindowsSerialPorts
	{
		public static IReadOnlyList<SerialPortInfo> List()
			=> SerialPort.GetPortNames()
						 .Distinct(StringComparer.OrdinalIgnoreCase)
						 .OrderBy(name => name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(3), out int number) ? number : int.MaxValue)
						 .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
						 .Select(name => new SerialPortInfo(name, name, "com"))
						 .ToList();
	}
}