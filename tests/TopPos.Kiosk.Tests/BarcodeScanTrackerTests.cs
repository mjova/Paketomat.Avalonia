using System.Collections.Concurrent;
using Flatsoft.Common;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	public class BarcodeScanTrackerTests
	{
		/// <summary>
		/// Kurir na preuzimanju isteklog paketa skenira pogrešan barkod, pa ispravan dok još stoji poruka o pogrešnom (callback
		/// prvog skena traje). Ranije je tracker posle neprihvaćenog skena brisao barkod, pa i taj drugi: kiosk ga je zaboravio
		/// i kasnije istekao na Start bez potvrde pražnjenja.
		/// </summary>
		[Fact]
		public async Task Scan_during_callback_of_rejected_scan_is_delivered_after_it()
		{
			// Port se ne otvara: tracker samo postavlja handler skenera, a test ga poziva direktno.
			var scanner = new BarcodeScannerClient(new BarcodeScannerConfiguration {
															ComPort = new ComPortConfiguration { PortName = "COM250", BaudRate = 9600, DataBits = 8, Parity = "None" },
															MinimumBarcodeLength = 1,
														},
														null, CancellationToken.None);
			var tracker = new BarcodeScanTracker(scanner, TimeSpan.FromSeconds(30), 1, null);
			var received = new ConcurrentQueue<string?>();
			var mismatchMessage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			var done = tracker.Start(async barcode => {
										received.Enqueue(barcode);
										if (barcode == "WRONG") {
											await mismatchMessage.Task;     // poruka o pogrešnom barkodu još stoji
											return (false, null);
										}
										return (true, null);
									});

			try {
				await scanner.ProcessBarcode!("WRONG");
				await WaitUntil(() => received.Contains("WRONG"));
				await scanner.ProcessBarcode!("RIGHT");        // dok callback prvog skena traje
				mismatchMessage.SetResult();

				Assert.Same(done, await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(5))));
				Assert.Equal(["WRONG", "RIGHT"], received);
			}
			finally {
				// v4: i kad drugi sken baci — StopAsync čeka započeti callback, pa bez ovoga test ne bi prijavio izvornu grešku.
				mismatchMessage.TrySetResult();
				await tracker.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
			}
		}

		private static async Task WaitUntil(Func<bool> condition)
		{
			var deadline = DateTime.UtcNow.AddSeconds(5);
			while (!condition()) {
				Assert.True(DateTime.UtcNow < deadline, "uslov nije ispunjen za 5 s");
				await Task.Delay(20);
			}
		}
	}
}