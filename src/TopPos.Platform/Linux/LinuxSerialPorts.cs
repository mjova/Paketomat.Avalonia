namespace TopPos.Platform.Linux
{
	/// <summary>
	/// Serijski portovi iz sysfs-a (<c>/sys/class/tty</c>), bez root-a: <c>ttyS*</c> samo sa pravim UART-om (atribut <c>type</c>
	/// različit od 0; kernel pravi <c>ttyS0</c>–<c>ttyS31</c> i bez hardvera), <c>ttyUSB*</c> i <c>ttyACM*</c> uvek. USB port dobija
	/// stabilno ime iz <c>/dev/serial/by-id</c> kad ga udev napravi.
	/// </summary>
	internal sealed class LinuxSerialPorts(string sysClassTty, string devDirectory)
	{
		public LinuxSerialPorts() : this("/sys/class/tty", "/dev") { }

		public IReadOnlyList<SerialPortInfo> List()
		{
			if (!Directory.Exists(sysClassTty)) {
				return [];
			}
			var stableNames = StableNamesByDevice();
			var ports = new List<SerialPortInfo>();
			foreach (string name in Directory.EnumerateFileSystemEntries(sysClassTty).Select(Path.GetFileName).OfType<string>()) {
				string device = Path.Combine(devDirectory, name);
				if (name.StartsWith("ttyS", StringComparison.Ordinal) && IsDigits(name[4..])) {
					if (HasUart(name)) {
						ports.Add(new SerialPortInfo(device, device, "uart"));
					}
				}
				else if ((name.StartsWith("ttyUSB", StringComparison.Ordinal) && IsDigits(name[6..]))
						 || (name.StartsWith("ttyACM", StringComparison.Ordinal) && IsDigits(name[6..]))) {
					ports.Add(new SerialPortInfo(stableNames.GetValueOrDefault(device, device), device, "usb"));
				}
			}
			// Prvo portovi na ploči, pa USB; unutar vrste po broju (ttyS2 pre ttyS10).
			return ports.OrderBy(p => p.Kind == "uart" ? 0 : 1)
						.ThenBy(p => Prefix(p.Device), StringComparer.Ordinal)
						.ThenBy(p => Number(p.Device))
						.ToList();
		}

		// Nepoznat tip (0) = kernel je rezervisao ime, ali hardvera nema. Bez atributa (stariji kernel) port se ne odbacuje.
		private bool HasUart(string name)
		{
			string typeFile = Path.Combine(sysClassTty, name, "type");
			try {
				return !File.Exists(typeFile) || File.ReadAllText(typeFile).Trim() != "0";
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				return true;
			}
		}

		private Dictionary<string, string> StableNamesByDevice()
		{
			var result = new Dictionary<string, string>(StringComparer.Ordinal);
			string byId = Path.Combine(devDirectory, "serial", "by-id");
			if (!Directory.Exists(byId)) {
				return result;
			}
			foreach (string link in Directory.EnumerateFileSystemEntries(byId).Order(StringComparer.Ordinal)) {
				string? target = new FileInfo(link).LinkTarget;
				if (target == null) {
					continue;
				}
				string device = Path.GetFullPath(Path.Combine(byId, target));
				result.TryAdd(device, link);
			}
			return result;
		}

		private static bool IsDigits(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

		private static string Prefix(string device) => Path.GetFileName(device).TrimEnd("0123456789".ToCharArray());

		private static int Number(string device)
		{
			string name = Path.GetFileName(device);
			return int.TryParse(name[Prefix(device).Length..], out int number) ? number : int.MaxValue;
		}
	}
}