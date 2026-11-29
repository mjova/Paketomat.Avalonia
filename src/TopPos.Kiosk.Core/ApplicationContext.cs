using TopPos.Service;

namespace TopPos.Kiosk
{
	// Used for writing header log entries into each rolling log file. v4: sekcije su null kod nepodešenog paketomata (nema
	// konfiguracije ili je oznaka prazna).
	public class ApplicationContext
    {
		public string? ApplicationName { get; set; }
		public string? VersionLabel { get; set; }
		public string? ApplicationVersion { get; set; }
		public string? GitHash { get; set; }
		public string? NetFrameworkDescription { get; set; }
		public LockerConfiguration? LockerConfiguration { get; set; }
		public TopPosServiceConfiguration? TopPosServiceConfiguration { get; set; }
		public PosTerminalConfiguration? PosClientConfiguration { get; set; }
		public BarcodeScannerConfiguration? BarcodeScannerConfiguration { get; set; }
	}
}