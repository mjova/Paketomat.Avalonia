using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TopPos.Kiosk.ViewModels;

namespace TopPos.Kiosk.UI.Views
{
	public partial class DeviceStatusView : UserControl
	{
		public DeviceStatusView()
		{
			InitializeComponent();
			// Fokus prelazi sa Home (kiosk ispod je ugašen) na „Zatvori“, kao u v2 modalnom prozoru.
			Loaded += (_, _) => CloseButton.Focus();
			// Svaki dodir ili taster u sloju produžava rok neaktivnosti (tunnel, i kad ga kontrola obradi).
			AddHandler(PointerPressedEvent, (_, _) => (DataContext as DeviceStatusViewModel)?.Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
			AddHandler(KeyDownEvent, (_, _) => (DataContext as DeviceStatusViewModel)?.Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
		}
	}
}