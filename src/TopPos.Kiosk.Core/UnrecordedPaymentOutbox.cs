using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TopPos.Agent.Contracts;

namespace TopPos.Kiosk
{
	/// <summary>
	/// Trajni red uplata koje je kiosk naplatio karticom, a server ih nije evidentirao (outbox za Agenta, ugovor: v2
	/// doc/notes/Info/Ugovor pipe komandi/UnrecordedPayments.md). Povod: RSBG-DE-Test111, 16.12.2026 — potvrda odbijena zbog
	/// pogrešnih POS kredencijala, a posle ispravke server je odbio jer je paket istekao; kupcu skinuto 4,00, o tome samo red u logu.
	///
	/// Stavka nastaje kad server potvrdu trajno odbije (400), javi da je uplata za paket već evidentirana, kad potvrda posle 48 h
	/// ispadne iz reda (sve <see cref="UnrecordedPayment.Final"/>=true), ili kao upozorenje kad se potvrda ponavlja duže od praga
	/// (<see cref="UnrecordedPayment.Final"/>=false; ako je server kasnije primi → <see cref="UnrecordedPayment.Resolved"/>).
	/// Stavka ostaje dok je Agent ne potvrdi (<see cref="Ack"/>), i posle restarta. Broj pokušaja i poslednji odgovor servera
	/// se pamte samo u memoriji (fajl se ne piše pri svakom ponavljanju).
	///
	/// Bezbedno za više niti: red puni pozadinski red potvrda i tok plaćanja, čita ga kanal ka Agentu.
	/// </summary>
	public sealed class UnrecordedPaymentOutbox
	{
		public const int MaxServerMessageLength = 500;

		private readonly object _lock = new();
		private readonly string _path;
		private readonly string? _currency;
		private readonly TimeSpan _warningAfter;
		private readonly TimeProvider _timeProvider;
		private readonly ILogger _logger;
		private readonly List<StoredEntry> _entries = [];
		// Ključ uplate → pokušaji potvrde od pokretanja kioska (i pre nego što stavka nastane).
		private readonly Dictionary<string, Attempts> _attempts = [];
		// Fajl postoji, a nije učitan (ni sklonjen): upis bi prepisao stavke iz njega. Do restarta red radi samo iz memorije.
		private bool _fileWriteBlocked;

		/// <param name="path">Fajl reda; prazna putanja → red samo u memoriji.</param>
		/// <param name="currency">Numerički ISO 4217 kod valute (POS konfiguracija), za <see cref="UnrecordedPayment.Currency"/>.</param>
		/// <param name="warningAfter">Posle koliko ponavljanja potvrde od naplate nastaje upozorenje (<see cref="UnrecordedPayment.Final"/>=false).</param>
		public UnrecordedPaymentOutbox(string? path, string? currency, TimeSpan warningAfter, ILogger logger, TimeProvider? timeProvider = null)
		{
			_path = path ?? "";
			_currency = string.IsNullOrWhiteSpace(currency) ? null : currency;
			_warningAfter = warningAfter;
			_logger = logger ?? throw new ArgumentNullException(nameof(logger));
			_timeProvider = timeProvider ?? TimeProvider.System;
			Load();
		}

		/// <summary>Promena broja stavki; poziva se pod lock-om reda, mora biti kratak i bez poziva nazad u red.</summary>
		public event Action<int>? CountChanged;

		public int Count {
			get { lock (_lock) { return _entries.Count; } }
		}

		/// <summary>Ključ uplate: kod paketa, transakcija i terminal (isti za plaćanje i za kopiju u redu potvrda).</summary>
		public static string KeyOf(PaymentConfirmation payment) => $"{payment.UnlockCode}|{payment.TransactionNumber}|{payment.TidNumber}";

		/// <summary>
		/// Ishod jednog pokušaja potvrde uplate (u toku plaćanja ili iz reda potvrda). <paramref name="httpStatus"/> je kod
		/// odgovora servera, <c>null</c> kad odgovora nije bilo.
		/// </summary>
		public void Record(PaymentConfirmation payment, ConfirmationSendResult result, int? httpStatus, string? serverMessage)
		{
			ArgumentNullException.ThrowIfNull(payment);
			lock (_lock) {
				var key = KeyOf(payment);
				var now = _timeProvider.GetUtcNow();
				if (!_attempts.TryGetValue(key, out var attempts)) {
					attempts = new Attempts();
				}
				attempts.Count++;
				attempts.LastAtUtc = now;
				attempts.Status = httpStatus;
				attempts.Message = Truncate(serverMessage);
				var entry = _entries.FirstOrDefault(e => e.Key == key);

				switch (result) {
					case ConfirmationSendResult.Delivered:
						_attempts.Remove(key);
						if (entry is { Item: { Final: false, Resolved: false } }) {
							Apply(entry.Item, attempts);
							entry.Item.Resolved = true;
							_logger.LogWarning($"{nameof(UnrecordedPaymentOutbox)}: {Describe(entry.Item)} - server je uplatu primio posle upozorenja; " +
												"stavka čeka potvrdu Agenta.");
							Save();
						}
						return;

					case ConfirmationSendResult.Retry:
						_attempts[key] = attempts;
						if (entry != null) {
							if (!entry.Item.Final && !entry.Item.Resolved) {
								Apply(entry.Item, attempts);	// samo u memoriji
							}
							return;
						}
						if (now - PaidAtUtc(payment, now) < _warningAfter) {
							return;
						}
						entry = Add(key, payment, UnrecordedPaymentKinds.Unrecorded, final: false, attempts);
						_logger.LogWarning($"{nameof(UnrecordedPaymentOutbox)}: {Describe(entry.Item)} - potvrda se ponavlja duže od " +
											$"{_warningAfter.TotalMinutes:0} min; upozorenje za Agenta.");
						Save();
						return;

					case ConfirmationSendResult.AlreadyDelivered:
						_attempts.Remove(key);
						entry = Finalize(entry, key, payment, UnrecordedPaymentKinds.AlreadyRecorded, attempts);
						_logger.LogWarning($"{nameof(UnrecordedPaymentOutbox)}: {Describe(entry.Item)} - server javlja da je uplata za paket već " +
											"evidentirana; moguća dupla naplata, prijava Agentu.");
						Save();
						return;

					default:
						_attempts.Remove(key);
						entry = Finalize(entry, key, payment, UnrecordedPaymentKinds.Unrecorded, attempts);
						_logger.LogError($"{nameof(UnrecordedPaymentOutbox)}: {Describe(entry.Item)} - naplaćeno, a server uplatu nije evidentirao; " +
										"prijava Agentu (potreban povraćaj).");
						Save();
						return;
				}
			}
		}

		/// <summary>Potvrda je ispala iz reda potvrda jer je server nije primio ni posle 48 h.</summary>
		public void RecordExpired(PaymentConfirmation payment)
		{
			ArgumentNullException.ThrowIfNull(payment);
			lock (_lock) {
				var key = KeyOf(payment);
				if (!_attempts.Remove(key, out var attempts)) {
					attempts = new Attempts();
				}
				var entry = Finalize(_entries.FirstOrDefault(e => e.Key == key), key, payment, UnrecordedPaymentKinds.Unrecorded, attempts);
				_logger.LogError($"{nameof(UnrecordedPaymentOutbox)}: {Describe(entry.Item)} - potvrda nije primljena ni posle " +
								$"{ConfirmationQueue<PaymentConfirmation>.MaxPendingAge.TotalHours} h; prijava Agentu (potreban povraćaj).");
				Save();
			}
		}

		/// <summary>
		/// Kopija stavki, najviše <paramref name="max"/>: prvo konačne i razrešene (Agent ih potvrđuje i briše), pa upozorenja,
		/// u svakoj grupi najstarije prvo — upozorenja koja se ne potvrđuju ne smeju da zaklone noviju konačnu stavku.
		/// </summary>
		public List<UnrecordedPayment> Get(int max)
		{
			lock (_lock) {
				return _entries.Select(e => e.Item)
								.OrderBy(i => i.Final || i.Resolved ? 0 : 1)
								.ThenBy(i => i.PaidAtUtc)
								.Take(Math.Max(0, max))
								.Select(Copy)
								.ToList();
			}
		}

		/// <summary>
		/// Da li u redu postoji naplata za paket (<see cref="UnrecordedPayment.ParcelRef"/>) koju server nije evidentirao i nije
		/// razrešena — zaštita od nove naplate istog paketa (<see cref="PaymentConfirmationSender.HasPendingPayment"/>).
		/// </summary>
		public bool HasUnrecorded(Func<string?, bool> parcelMatches)
		{
			ArgumentNullException.ThrowIfNull(parcelMatches);
			lock (_lock) {
				return _entries.Any(e => e.Item is { Kind: UnrecordedPaymentKinds.Unrecorded, Resolved: false } && parcelMatches(e.Item.ParcelRef));
			}
		}

		/// <summary>
		/// Briše potvrđene stavke koje su <see cref="UnrecordedPayment.Final"/> ili <see cref="UnrecordedPayment.Resolved"/>;
		/// stavka koja se još ponavlja ostaje (inače bi nestala pre konačnog ishoda). Vraća broj obrisanih.
		/// </summary>
		public int Ack(IEnumerable<string> ids)
		{
			ArgumentNullException.ThrowIfNull(ids);
			var wanted = ids.Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			lock (_lock) {
				var removed = _entries.Where(e => wanted.Contains(e.Item.Id) && (e.Item.Final || e.Item.Resolved)).ToList();
				var kept = _entries.Count(e => wanted.Contains(e.Item.Id)) - removed.Count;
				foreach (var entry in removed) {
					_entries.Remove(entry);
					_logger.LogInformation($"{nameof(UnrecordedPaymentOutbox)}: {Describe(entry.Item)} - Agent potvrdio prijem; uklonjena iz reda.");
				}
				if (kept > 0) {
					_logger.LogWarning($"{nameof(UnrecordedPaymentOutbox)}: Agent potvrdio {kept} stavki koje se još ponavljaju; ostaju u redu.");
				}
				if (removed.Count > 0) {
					CountChanged?.Invoke(_entries.Count);
					Save();
				}
				return removed.Count;
			}
		}

		// Pod _lock-om.
		private StoredEntry Add(string key, PaymentConfirmation payment, string kind, bool final, Attempts attempts)
		{
			var now = _timeProvider.GetUtcNow();
			var item = new UnrecordedPayment {
				Id = Guid.NewGuid().ToString(),
				Kind = kind,
				Final = final,
				PaidAtUtc = PaidAtUtc(payment, now),
				Amount = payment.Amount,
				Currency = _currency,
				TransactionId = payment.TransactionNumber,
				Terminal = payment.TidNumber,
				AuthorizationCode = payment.AuthorizationCode,
				ParcelRef = payment.UnlockCode,
			};
			Apply(item, attempts);
			var entry = new StoredEntry { Key = key, Item = item };
			_entries.Add(entry);
			CountChanged?.Invoke(_entries.Count);
			return entry;
		}

		// Pod _lock-om: konačan ishod za postojeću stavku (upozorenje) ili novu.
		private StoredEntry Finalize(StoredEntry? entry, string key, PaymentConfirmation payment, string kind, Attempts attempts)
		{
			if (entry == null) {
				return Add(key, payment, kind, final: true, attempts);
			}
			entry.Item.Kind = kind;
			entry.Item.Final = true;
			entry.Item.Resolved = false;
			Apply(entry.Item, attempts);
			return entry;
		}

		private static void Apply(UnrecordedPayment item, Attempts attempts)
		{
			// Posle restarta brojanje kreće od nule: zadržava se veći broj (iz fajla).
			item.Attempts = Math.Max(item.Attempts, attempts.Count);
			if (attempts.LastAtUtc != null) {
				item.LastAttemptAtUtc = attempts.LastAtUtc;
				item.ServerStatus = attempts.Status;
				item.ServerMessage = attempts.Message;
			}
		}

		private static DateTimeOffset PaidAtUtc(PaymentConfirmation payment, DateTimeOffset now)
			=> payment.CreatedUtc is { } created ? new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc)) : now;

		private static string? Truncate(string? message)
			=> message is { Length: > MaxServerMessageLength } ? message[..MaxServerMessageLength] : message;

		private static UnrecordedPayment Copy(UnrecordedPayment i) => new() {
			Id = i.Id, Kind = i.Kind, Final = i.Final, Resolved = i.Resolved, PaidAtUtc = i.PaidAtUtc, Amount = i.Amount,
			Currency = i.Currency, TransactionId = i.TransactionId, Terminal = i.Terminal, AuthorizationCode = i.AuthorizationCode,
			ParcelRef = i.ParcelRef, Attempts = i.Attempts, LastAttemptAtUtc = i.LastAttemptAtUtc, ServerStatus = i.ServerStatus,
			ServerMessage = i.ServerMessage,
		};

		private static string Describe(UnrecordedPayment i)
			=> $"uplata [Id={i.Id}, Kind={i.Kind}, Final={i.Final}, ParcelRef={i.ParcelRef}, TransactionId={i.TransactionId}, " +
			   $"Terminal={i.Terminal}, AuthorizationCode={i.AuthorizationCode}, Amount={i.Amount}, PaidAtUtc={i.PaidAtUtc:O}, " +
			   $"ServerStatus={i.ServerStatus}, ServerMessage={i.ServerMessage}]";

		private string FullPath => string.IsNullOrWhiteSpace(_path) ? "(putanja nije zadata)" : Path.GetFullPath(_path);

		// Fajl koji ne može da se učita ne sme da prepiše prvi sledeći upis (u njemu su neprijavljene naplate): oštećen se
		// sklanja u stranu, a nedostupan ostaje gde je i upis se zabranjuje do restarta.
		private void Load()
		{
			if (string.IsNullOrWhiteSpace(_path)) {
				_fileWriteBlocked = true;
				_logger.LogCritical($"{nameof(UnrecordedPaymentOutbox)}: putanja fajla nije zadata; neevidentirane uplate se ne upisuju na disk " +
									"(restart ih gubi). Ispraviti konfiguraciju.");
				return;
			}
			try {
				List<StoredEntry>? loaded;
				using (var stream = File.OpenRead(_path)) {
					loaded = JsonSerializer.Deserialize<List<StoredEntry>>(stream);
				}
				if (loaded == null || loaded.Any(e => e?.Item == null || string.IsNullOrEmpty(e.Key))) {
					throw new JsonException("fajl ne sadrži ispravnu listu stavki");
				}
				_entries.AddRange(loaded);
				if (_entries.Count > 0) {
					_logger.LogWarning($"{nameof(UnrecordedPaymentOutbox)}: učitano {_entries.Count} neevidentiranih uplata iz {FullPath}.");
				}
			}
			catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
				// nema neprijavljenih uplata
			}
			catch (JsonException ex) {
				var preserved = $"{_path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
				try {
					File.Move(_path, preserved);
					_logger.LogError(ex, $"{nameof(UnrecordedPaymentOutbox)}: fajl {FullPath} je oštećen; sačuvan kao {Path.GetFullPath(preserved)} - " +
										"uplate iz njega proveriti ručno.");
				}
				catch (Exception exMove) {
					_fileWriteBlocked = true;
					_logger.LogCritical(exMove, $"{nameof(UnrecordedPaymentOutbox)}: oštećen fajl {FullPath} nije sklonjen; do restarta se red ne upisuje na disk.");
				}
			}
			catch (Exception ex) {
				_fileWriteBlocked = true;
				_logger.LogCritical(ex, $"{nameof(UnrecordedPaymentOutbox)}: fajl {FullPath} nije učitan i ostaje netaknut; do restarta se red ne upisuje na disk.");
			}
		}

		// Pod _lock-om. Privremeni fajl pa zamena: prekid usred upisa ostavlja prethodni fajl netaknut.
		private void Save()
		{
			if (_fileWriteBlocked) {
				_logger.LogError($"{nameof(UnrecordedPaymentOutbox)}: upis u {FullPath} je zabranjen; red je samo u memoriji.");
				return;
			}
			var tempPath = _path + ".tmp";
			try {
				var json = JsonSerializer.Serialize(_entries);
				using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
					stream.Write(Encoding.UTF8.GetBytes(json));
					stream.Flush(flushToDisk: true);
				}
				File.Move(tempPath, _path, overwrite: true);
			}
			catch (Exception ex) {
				// Critical: izvorni red potvrda uplatu briše nezavisno od ovog upisa, pa je do sledećeg upisa prijava samo u memoriji.
				_logger.LogCritical(ex, $"{nameof(UnrecordedPaymentOutbox)}: upis u {FullPath} nije uspeo; red je samo u memoriji do sledećeg upisa. " +
									$"Stavke: {string.Join("; ", _entries.Select(e => Describe(e.Item)))}");
				try {
					File.Delete(tempPath);
				}
				catch (Exception) {
					// privremeni fajl ne smeta: sledeći upis ga prepisuje
				}
			}
		}

		private sealed class StoredEntry
		{
			public string Key { get; set; } = "";

			public UnrecordedPayment Item { get; set; } = new();
		}

		private sealed class Attempts
		{
			public int Count;
			public DateTimeOffset? LastAtUtc;
			public int? Status;
			public string? Message;
		}
	}
}
