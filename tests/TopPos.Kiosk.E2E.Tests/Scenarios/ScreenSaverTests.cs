using System.Diagnostics;
using System.Text.Json.Nodes;
using TopPos.Kiosk.Workflow;
using TopPos.E2E.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace TopPos.E2E.Tests.Scenarios
{
	/// <summary>
	/// Čuvar ekrana (v4, odluka korisnika 7.12.2026): posle roka bez aktivnosti na Start-u prekriva kiosk; prvi pravi dodir
	/// (na dugme ispod njega) ga samo gasi, a sledeći radi kao inače. Rok je najmanji dozvoljeni (30 s); u ostalim testovima
	/// je čuvar isključen (Config/client.app-configuration.json). Uz to beleži potrošnju procesora kiosk-a bez čuvara i sa
	/// njim (softversko crtanje na VM-u), bez provere praga.
	/// </summary>
	[Collection(E2ECollection.Name)]
	public sealed class ScreenSaverTests(ITestOutputHelper output)
	{
		private static readonly TimeSpan __idle = TimeSpan.FromSeconds(30);
		private static readonly TimeSpan __cpuWindow = TimeSpan.FromSeconds(10);

		[RealMouseFact]
		public Task FirstTouchOnlyHidesScreenSaver_NextTouchWorks()
		{
			var options = new KioskOptions {
				ConfigureClient = c => c["ScreenSaver"] = new JsonObject {
					["Enabled"] = true,
					["IdleTimeInSeconds"] = (int) __idle.TotalSeconds,
					["Text"] = "Dodirni ekran\nTouch the screen",
					["TextColor"] = "Orange",
				},
			};
			return KioskSession.RunAsync(nameof(FirstTouchOnlyHidesScreenSaver_NextTouchWorks), output, options, async kiosk => {
				// Tačka dugmeta pre čuvara (posle njega je dugme ispod sloja), pa potrošnja na Start-u bez čuvara.
				var pickUp = await kiosk.Ui.GetClickablePointAsync("StartPage.RecipientPickUpPackage");
				output.WriteLine($"CPU kiosk-a na Start-u bez čuvara: {await CpuPercentAsync(kiosk.ClientProcessId):0.0} % jednog jezgra");

				await kiosk.Ui.WaitForAsync("ScreenSaver.Text", __idle + TimeSpan.FromSeconds(15));
				output.WriteLine($"CPU kiosk-a dok je čuvar prikazan: {await CpuPercentAsync(kiosk.ClientProcessId):0.0} % jednog jezgra");
				await kiosk.Ui.WaitForAsync("ScreenSaver.Text");	// i dalje prikazan (merenje nije aktivnost)

				var mark = kiosk.Log.Mark();
				await kiosk.Ui.ClickAtAsync(pickUp, "StartPage.RecipientPickUpPackage ispod čuvara");
				await kiosk.Ui.WaitForHiddenAsync("ScreenSaver.Text");
				await Task.Delay(TimeSpan.FromSeconds(1.5));	// dugme kreće posle odziva (200 ms)
				Assert.Empty(kiosk.Log.TransitionsAfter(mark));
				await kiosk.Ui.WaitForPageAsync("StartPage");

				await kiosk.Ui.ClickAtAsync(pickUp, "StartPage.RecipientPickUpPackage");
				await kiosk.WaitForStateAsync(WorkflowState.RecipientCodeInput, mark);

				var homeMark = kiosk.Log.Mark();
				await kiosk.Ui.PressWithMouseAsync("Header.Home");
				await kiosk.WaitForStateAsync(WorkflowState.Start, homeMark);
			});
		}

		// Procesorsko vreme procesa kroz trajanje merenja (100 % = jedno jezgro ceo period).
		private static async Task<double> CpuPercentAsync(int processId)
		{
			using var process = Process.GetProcessById(processId);
			var before = process.TotalProcessorTime;
			var elapsed = Stopwatch.StartNew();
			await Task.Delay(__cpuWindow);
			process.Refresh();
			return (process.TotalProcessorTime - before).TotalMilliseconds / elapsed.Elapsed.TotalMilliseconds * 100;
		}
	}
}
