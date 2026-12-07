using Flatsoft.Common.UI;
using Microsoft.Extensions.Logging;

namespace TopPos.Kiosk.ViewModels
{
	/// <summary>
	/// v4: čuvar ekrana — crna površina preko celog prozora sa tekstom koji skače na novo mesto. Pali se posle
	/// <see cref="ScreenSaverConfiguration.IdleTimeInSeconds"/> bez aktivnosti, samo dok je dozvoljen (<see cref="SetAllowed"/>:
	/// slobodan kiosk — početni ekran, i kad paketomat nije u funkciji, i dok čeka konfiguraciju). Gasi ga svaka aktivnost
	/// (<see cref="NotifyActivity"/>): dodir, taster, skeniran barkod, promena stanja toka. Prvi dodir ne stiže do kiosk-a — to
	/// rešava prikaz (glavni prozor).
	/// Stanje se menja samo na UI niti (pozivi sa drugih niti idu u njen red); vreme meri <see cref="Tick"/>, koji prikaz zove
	/// svake sekunde.
	/// </summary>
	public sealed class ScreenSaverViewModel : Flatsoft.Common.UI.ViewModelBase
	{
		private readonly ScreenSaverConfiguration _settings;
		private readonly TimeProvider _time;
		private readonly Random _random;
		private readonly ILogger? _logger;
		private readonly TimeSpan _idleTime;
		private readonly TimeSpan _moveInterval;
		private long _lastActivity;
		private long _lastMove;
		private bool _isAllowed;
		private bool _isShown;
		private double _textX = 0.5;
		private double _textY = 0.5;

		/// <param name="settings">Proverena podešavanja (<see cref="ScreenSaverConfiguration.Normalize"/>).</param>
		/// <param name="timeProvider">Za testove; podrazumevano sistemsko vreme.</param>
		/// <param name="random">Za testove (položaj teksta).</param>
		public ScreenSaverViewModel(ScreenSaverConfiguration settings, ILogger? logger, TimeProvider? timeProvider = null, Random? random = null)
		{
			_settings = settings;
			_logger = logger;
			_time = timeProvider ?? TimeProvider.System;
			_random = random ?? Random.Shared;
			_idleTime = TimeSpan.FromSeconds(settings.IdleTimeInSeconds);
			_moveInterval = TimeSpan.FromSeconds(settings.MoveIntervalInSeconds);
			_lastActivity = _time.GetTimestamp();
		}

		public string Text => _settings.Text;

		public string TextColor => _settings.TextColor;

		/// <summary>Čuvar je prikazan.</summary>
		public bool IsShown {
			get => _isShown;
			private set => SetProperty(ref _isShown, value);
		}

		/// <summary>Vodoravni položaj teksta u slobodnom prostoru (0 = levo, 1 = desno).</summary>
		public double TextX {
			get => _textX;
			private set => SetProperty(ref _textX, value);
		}

		/// <summary>Uspravni položaj teksta u slobodnom prostoru (0 = gore, 1 = dole).</summary>
		public double TextY {
			get => _textY;
			private set => SetProperty(ref _textY, value);
		}

		/// <summary>
		/// Da li čuvar sme da se upali (kiosk je slobodan i ništa drugo ne traži ekran). Promena je i aktivnost: rok teče od nje,
		/// a zabrana gasi prikazan čuvar.
		/// </summary>
		public void SetAllowed(bool allowed) => UiThread.Raise(() => {
			if (_isAllowed != allowed) {
				_isAllowed = allowed;
				Restart();
			}
		});

		/// <summary>Aktivnost: gasi čuvar i rok počinje ispočetka. Sme sa bilo koje niti.</summary>
		public void NotifyActivity() => UiThread.Raise(Restart);

		/// <summary>Otkucaj (UI nit, prikaz ga zove svake sekunde): pali čuvar posle roka, odnosno pomera tekst.</summary>
		public void Tick()
		{
			if (!_settings.Enabled || !_isAllowed) {
				return;
			}
			if (!IsShown) {
				if (_time.GetElapsedTime(_lastActivity) >= _idleTime) {
					MoveText();
					IsShown = true;
					_logger?.LogDebug("Čuvar ekrana: uključen posle {Seconds} s bez aktivnosti.", _settings.IdleTimeInSeconds);
				}
			}
			else if (_time.GetElapsedTime(_lastMove) >= _moveInterval) {
				MoveText();
			}
		}

		private void Restart()
		{
			_lastActivity = _time.GetTimestamp();
			if (IsShown) {
				IsShown = false;
				_logger?.LogDebug("Čuvar ekrana: isključen.");
			}
		}

		private void MoveText()
		{
			TextX = _random.NextDouble();
			TextY = _random.NextDouble();
			_lastMove = _time.GetTimestamp();
		}
	}
}
