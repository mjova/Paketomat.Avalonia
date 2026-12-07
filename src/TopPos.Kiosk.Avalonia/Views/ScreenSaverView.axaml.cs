using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TopPos.Kiosk.ViewModels;

namespace TopPos.Kiosk.UI.Views
{
	public partial class ScreenSaverView : UserControl
	{
		private ScreenSaverViewModel? _viewModel;

		public ScreenSaverView()
		{
			InitializeComponent();
			Area.SizeChanged += (_, _) => PlaceText();
		}

		/// <summary>Da li je tekst boja koju prikaz zna (ime ili #RRGGBB); za <see cref="ScreenSaverConfiguration.Normalize"/>.</summary>
		public static bool IsValidColor(string text) => Color.TryParse(text, out _);

		protected override void OnDataContextChanged(EventArgs e)
		{
			base.OnDataContextChanged(e);
			if (_viewModel != null) {
				_viewModel.PropertyChanged -= OnViewModelPropertyChanged;
			}
			_viewModel = DataContext as ScreenSaverViewModel;
			if (_viewModel != null) {
				_viewModel.PropertyChanged += OnViewModelPropertyChanged;
				Label.Foreground = new SolidColorBrush(Color.TryParse(_viewModel.TextColor, out var color) ? color : Colors.White);
			}
			PlaceText();
		}

		private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName is nameof(ScreenSaverViewModel.TextX) or nameof(ScreenSaverViewModel.TextY) or nameof(ScreenSaverViewModel.IsShown)) {
				PlaceText();
			}
		}

		// Tekst ceo ostaje na ekranu: širi od ekrana se prelama (uski uspravni ekran, 600 px), a položaj (0..1) je udeo
		// slobodnog prostora oko njega.
		private void PlaceText()
		{
			if (_viewModel == null) {
				return;
			}
			Label.MaxWidth = Area.Bounds.Width > 0 ? Area.Bounds.Width : double.PositiveInfinity;
			Label.Measure(Size.Infinity);
			var free = new Size(Math.Max(0, Area.Bounds.Width - Label.DesiredSize.Width), Math.Max(0, Area.Bounds.Height - Label.DesiredSize.Height));
			Canvas.SetLeft(Label, Math.Round(_viewModel.TextX * free.Width));
			Canvas.SetTop(Label, Math.Round(_viewModel.TextY * free.Height));
		}
	}
}
