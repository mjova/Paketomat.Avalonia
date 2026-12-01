using Avalonia;
using TopPos.DeviceDiscovery;

namespace TopPos.Kiosk.UI
{
	internal static class Program
	{
		// Pre AppMain-a ne koristiti Avalonia API ni SynchronizationContext.
		// Detekcija uređaja (--detect) je režim bez UI-a: grana se pre Avalonia-e.
		[STAThread]
		public static int Main(string[] args)
			=> DetectionCommandLine.IsDetection(args)
				? DetectionProgram.Run(args)
				: BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnMainWindowClose);

		// Koristi ga i dizajner.
		public static AppBuilder BuildAvaloniaApp()
			=> AppBuilder.Configure<App>()
						 .UsePlatformDetect()
						 .WithInterFont()
						 .LogToTrace();
	}
}