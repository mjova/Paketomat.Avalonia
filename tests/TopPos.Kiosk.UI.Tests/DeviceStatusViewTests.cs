using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flatsoft.Common;
using TopPos.Kiosk.ViewModels;
using Xunit;

namespace TopPos.Kiosk.UI.Tests
{
	/// <summary>
	/// Status uređaja (dug pritisak na Home): dugme „Zatvori“ ostaje čitljivo kad je miš iznad njega i dok je pritisnuto.
	/// Fluent u tim stanjima menja pozadinu i tekst u šablonu; uređaj 25.11.2026: dugme je bilo crno sa crnim tekstom.
	/// </summary>
	public class DeviceStatusViewTests
	{
		[AvaloniaFact]
		public void Close_button_stays_readable_on_hover_and_press()
		{
			var languages = new LanguageManager(null);
			languages.LoadLanguageResources(Path.Combine(AppContext.BaseDirectory, "Languages"), ".lang", "sr");
			var vm = new DeviceStatusViewModel(null, null, null, languages, null) { CheckDelay = TimeSpan.Zero };
			Assert.True(vm.Initialize().IsCompleted);
			var window = new Window { Width = 1280, Height = 600, Content = new ContentControl { Content = vm } };
			window.Show();
			Dispatcher.UIThread.RunJobs();

			var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CloseButton");
			var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
			var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;

			AssertReadable(presenter, "bez miša");

			window.MouseMove(center);
			Dispatcher.UIThread.RunJobs();
			Assert.True(button.IsPointerOver);
			AssertReadable(presenter, "miš iznad");

			window.MouseDown(center, MouseButton.Left);
			Dispatcher.UIThread.RunJobs();
			Assert.True(button.IsPressed);
			AssertReadable(presenter, "pritisnuto");

			window.MouseUp(center, MouseButton.Left);
			Dispatcher.UIThread.RunJobs();
			Assert.True(vm.Closed.IsCompleted);
		}

		/// <summary>
		/// Servisni ključ: „Održavanje“ je ugašeno bez Agenta, a uz Agenta otvara unos ključa sa tastaturom unutar sloja (i na
		/// uspravnom ekranu 600×1024) i dugmetom „Nazad“.
		/// </summary>
		[AvaloniaTheory]
		[InlineData(1280, 800)]
		[InlineData(600, 1024)]
		public void Maintenance_opens_key_entry_that_fits_the_overlay(int width, int height)
		{
			var languages = new LanguageManager(null);
			languages.LoadLanguageResources(Path.Combine(AppContext.BaseDirectory, "Languages"), ".lang", "sr");
			using var unlock = new TopPos.Kiosk.AgentCommunication.ServiceUnlockCoordinator(logger: null);
			var vm = new DeviceStatusViewModel(null, null, null, languages, null, unlock) { CheckDelay = TimeSpan.Zero };
			var window = new Window { Width = width, Height = height, Content = new ContentControl { Content = vm } };
			window.Show();
			Dispatcher.UIThread.RunJobs();

			Button ById(string id) => window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == id);
			var maintenance = ById("DeviceStatus.Maintenance");
			Assert.True(maintenance.IsEffectivelyVisible);
			Assert.False(maintenance.IsEffectivelyEnabled);

			unlock.HandleState(1, new TopPos.Agent.Contracts.ServiceUnlockStatePayload { Available = true }, _ => true);
			Dispatcher.UIThread.RunJobs();
			Assert.True(maintenance.IsEffectivelyEnabled);

			maintenance.Command!.Execute(null);
			Dispatcher.UIThread.RunJobs();
			var keypad = window.GetVisualDescendants().OfType<TopPos.Kiosk.UI.Controls.NumericKeypad>().Single();
			Assert.True(keypad.IsEffectivelyVisible);
			Assert.False(maintenance.IsEffectivelyVisible);
			var back = ById("DeviceStatus.Unlock.Back");
			var bottom = back.TranslatePoint(new Point(0, back.Bounds.Height), window)!.Value;
			Assert.True(bottom.Y <= height, $"„Nazad“ je ispod ekrana ({bottom.Y} > {height})");

			back.Command!.Execute(null);
			Dispatcher.UIThread.RunJobs();
			Assert.True(maintenance.IsEffectivelyVisible);
		}

		/// <summary>
		/// Dodir bilo gde u sloju (i na zatamnjenoj pozadini) produžava rok neaktivnosti; bez dodira sloj se sam zatvara.
		/// </summary>
		[AvaloniaFact]
		public void Touch_anywhere_in_overlay_restarts_idle_timeout()
		{
			var languages = new LanguageManager(null);
			languages.LoadLanguageResources(Path.Combine(AppContext.BaseDirectory, "Languages"), ".lang", "sr");
			var vm = new DeviceStatusViewModel(null, null, null, languages, null) { CheckDelay = TimeSpan.Zero, IdleTimeout = TimeSpan.FromMilliseconds(400) };
			Assert.True(vm.Initialize().IsCompleted);
			var window = new Window { Width = 1280, Height = 800, Content = new ContentControl { Content = vm } };
			window.Show();
			Dispatcher.UIThread.RunJobs();
			var corner = new Point(5, 5);           // zatamnjena pozadina, van okvira sa uređajima

			for (var i = 0; i < 8; i++) {           // ukupno 800 ms, duže od roka
				Thread.Sleep(100);
				window.MouseDown(corner, MouseButton.Left);
				window.MouseUp(corner, MouseButton.Left);
				Dispatcher.UIThread.RunJobs();
				Assert.False(vm.Closed.IsCompleted, $"zatvoren posle {i + 1}. dodira");
			}

			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
			while (!vm.Closed.IsCompleted && DateTime.UtcNow < deadline) {
				Thread.Sleep(20);
				Dispatcher.UIThread.RunJobs();
			}
			Assert.True(vm.Closed.IsCompleted);
		}

		// Svetla pozadina i crn tekst (kao podrazumevano WPF dugme u v2).
		private static void AssertReadable(ContentPresenter presenter, string state)
		{
			var background = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background).Color;
			var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Foreground).Color;
			Assert.True(background.A == 255 && background.R + background.G + background.B > 3 * 180, $"{state}: pozadina {background}");
			Assert.True(foreground == Colors.Black, $"{state}: tekst {foreground}");
		}
	}
}