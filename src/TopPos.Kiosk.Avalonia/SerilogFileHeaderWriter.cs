using System.IO;
using System.Text;
using Serilog.Sinks.File;
using TopPos.Kiosk;
using TopPos.LockController;

namespace TopPos.Kiosk.Logging
{
	public static class SerilogHooks
    {
		// Full name of this static instance (TopPos.Kiosk.Logging.SerilogHooks.RollingFileHeaderWriter) is referenced from serilog.json
        public static FileHeaderWriter RollingFileHeaderWriter { get; } = new();
    }

	public class FileHeaderWriter : FileLifecycleHooks
	{
		private static bool _headerWrittenThisSession = false;

		public ApplicationContext? ApplicationContext { get; set; }

		public override Stream OnFileOpened(Stream underlyingStream, Encoding encoding)
		{
			bool isNewFile = underlyingStream.Length == 0;
			bool isFirstOpenInSession = !_headerWrittenThisSession;

			if (this.ApplicationContext is not null && (isNewFile || isFirstOpenInSession)) {
				// Make sure the format used to write header lines always matches the format specified in the serilog.json file
				// [{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj} {Properties}{NewLine}
				using var writer = new StreamWriter(underlyingStream, encoding, bufferSize: -1, leaveOpen: true);
				writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] -------------------------------------------------------------------------------------------------------- {{  }}");
				string versionLabel = string.IsNullOrWhiteSpace(this.ApplicationContext.VersionLabel) ? "" : $" [{this.ApplicationContext.VersionLabel}]";
				writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] {this.ApplicationContext.ApplicationName}{versionLabel} v{this.ApplicationContext.ApplicationVersion} {this.ApplicationContext.GitHash} {{  }}");
				writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] .NET runtime: {this.ApplicationContext.NetFrameworkDescription} {{  }}");

				// v4: nepodešen paketomat (KioskHost čeka konfiguraciju) nema sekcija uređaja.
				if (this.ApplicationContext is { LockerConfiguration: { } locker, BarcodeScannerConfiguration: { } scanner,
												PosClientConfiguration: { } pos, TopPosServiceConfiguration: { } service }) {
					string controller = locker.ControllerType;
					if (controller == LockControllerTypes.Serial) {
						controller += $" (COM port: {locker.ComPort})";
					}
					else if (controller == LockControllerTypes.NCU16L) {
						controller += $" (Addr: {locker.TcpController})";
					}
					else {
						controller += $" (UNKNOWN)";
					}

					writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] Paketomat: {locker.LockerId}, Broj pozicija: {locker.LockerBoxCount}, {controller} {{  }}");
					writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] Barkod skener: COM port: [{scanner.ComPort}], CRLF terminacija: {scanner.CarriageReturnBarcodeTermination} {{  }}");
					writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] POS: Instaliran: {pos.TerminalInstalled}, COM port: [{pos.ComPort}], IP: {pos.IpAddress} {{  }}");
					writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] TopPos servis: {service.BaseUrl}, Heartbeat: {service.HeartbeatFrequency} {{  }}");
				}
				else {
					writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] Paketomat: nepodešen (konfiguracija nije spremna) {{  }}");
				}
				writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} INF] -------------------------------------------------------------------------------------------------------- {{  }}");

				_headerWrittenThisSession = true;
			}

			return base.OnFileOpened(underlyingStream, encoding);
		}
	}
}