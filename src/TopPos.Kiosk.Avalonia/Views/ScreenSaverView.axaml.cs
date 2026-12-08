using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TopPos.Kiosk.ViewModels;

namespace TopPos.Kiosk.UI.Views
{
	public partial class ScreenSaverView : UserControl
	{
		private const double __minFontSize = 16;

		private readonly double _fontSize;
		private ScreenSaverViewModel? _viewModel;

		public ScreenSaverView()
		{
			InitializeComponent();
			_fontSize = Label.FontSize;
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

		// Tekst ceo ostaje na ekranu: širi od ekrana se prelama (uski uspravni ekran, 600 px), viši (mnogo redova, nizak ekran
		// 800x600) dobija manja slova, a položaj (0..1) je udeo slobodnog prostora oko njega.
		private void PlaceText()
		{
			if (_viewModel == null) {
				return;
			}
			Label.MaxWidth = Area.Bounds.Width > 0 ? Area.Bounds.Width : double.PositiveInfinity;
			Label.FontSize = _fontSize;
			Label.Measure(Size.Infinity);
			// Manja slova i ređe prelamanje: posle smanjenja tekst je obično niži nego po razmeri, pa je dovoljno nekoliko koraka.
			for (int step = 0; step < 5 && Area.Bounds.Height > 0 && Label.DesiredSize.Height > Area.Bounds.Height && Label.FontSize > __minFontSize; step++) {
				Label.FontSize = Math.Max(__minFontSize, Math.Floor(Label.FontSize * Area.Bounds.Height / Label.DesiredSize.Height));
				Label.Measure(Size.Infinity);
			}
			var free = new Size(Math.Max(0, Area.Bounds.Width - Label.DesiredSize.Width), Math.Max(0, Area.Bounds.Height - Label.DesiredSize.Height));
			Canvas.SetLeft(Label, Math.Round(_viewModel.TextX * free.Width));
			Canvas.SetTop(Label, Math.Round(_viewModel.TextY * free.Height));
		}
	}
}
