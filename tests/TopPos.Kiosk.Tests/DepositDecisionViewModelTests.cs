using System.Windows.Input;
using Flatsoft.Common;
using Flatsoft.Common.UI;
using TopPos.Kiosk.ViewModels;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	/// <summary>
	/// Odustajanje i Da/Ne pri ostavljanju odlučuju odmah, bez čekanja odziva klika (200 ms). U tom razmaku su ranije odlučivali
	/// drugi: zatvaranje vrata (potvrda ostavljanja posle odjave), istek roka (potvrda posle „Ne“), odgovor servera (vrata
	/// otvorena posle odustajanja) ili drugi taster („Ne“ posle „Da“ poništi potvrdu). Ovde se proverava samo ViewModel: da
	/// handler krene pri samom kliku; redosled sa tokom pokrivaju aktivator (TryDecide) i E2E.
	/// </summary>
	public class DepositDecisionViewModelTests
	{
		private static readonly LanguageManager __languages = new(null);

		/// <summary>Klik pokreće komandu; handler mora biti pozvan pre nego što se ExecuteAsync prvi put vrati.</summary>
		private static async Task AssertHandlerRunsOnClick(ICommand command, Action<Func<ValueTask>> setHandler)
		{
			var entered = false;
			var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			setHandler(() => {
				entered = true;
				return new ValueTask(release.Task);
			});

			var execution = ((IAsyncCommand) command).ExecuteAsync(null);
			Assert.True(entered, "handler nije pozvan pri kliku");
			release.SetResult();
			await execution;
		}

		[Fact]
		public Task Courier_scan_log_out_decides_on_click()
		{
			var vm = new CourierBarcodeScanViewModel(__languages, null);
			return AssertHandlerRunsOnClick(vm.CancelCommand, h => vm.HandleCancelClicked = h);
		}

		[Fact]
		public Task Sender_scan_cancel_decides_on_click()
		{
			var vm = new SenderBarcodeScanViewModel(__languages, null);
			return AssertHandlerRunsOnClick(vm.CancelCommand, h => vm.HandleCancelClicked = h);
		}

		[Fact]
		public Task Courier_deposit_log_out_decides_on_click()
		{
			var vm = new CourierPackageDepositViewModel(__languages, null);
			return AssertHandlerRunsOnClick(vm.CancelCommand, h => vm.HandleCancelClicked = h);
		}

		[Fact]
		public Task Sender_deposit_cancel_decides_on_click()
		{
			var vm = new SenderPackageDepositViewModel(__languages, null);
			return AssertHandlerRunsOnClick(vm.CancelCommand, h => vm.HandleCancelClicked = h);
		}

		[Fact]
		public Task Deposit_confirmation_yes_decides_on_click()
		{
			var vm = new CourierDepositConfirmationViewModel(__languages, null);
			return AssertHandlerRunsOnClick(vm.ConfirmCommand, h => vm.HandleConfirmClicked = h);
		}

		[Fact]
		public Task Deposit_confirmation_no_decides_on_click()
		{
			var vm = new CourierDepositConfirmationViewModel(__languages, null);
			return AssertHandlerRunsOnClick(vm.CancelCommand, h => vm.HandleCancelClicked = h);
		}

		/// <summary>„Svi paketi su uspešno preuzeti“ samo kad je preuzimanje bilo i potpuno.</summary>
		[Theory]
		[InlineData(false, false, false, true)]
		[InlineData(true, false, true, false)]
		[InlineData(true, true, false, false)]
		public void All_expired_packages_picked_up_only_when_pickup_is_complete(bool pickedUp, bool incomplete, bool allPickedUp, bool noExpired)
		{
			var vm = new CourierDepositPromptViewModel(__languages, null) { ExpiredPackagesPickedUp = pickedUp, ExpiredPickupIncomplete = incomplete };

			Assert.Equal(allPickedUp, vm.AllExpiredPackagesPickedUp);
			Assert.Equal(noExpired, vm.NoExpiredPackages);
		}
	}
}