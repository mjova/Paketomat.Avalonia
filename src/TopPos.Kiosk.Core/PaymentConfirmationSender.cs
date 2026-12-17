using Microsoft.Extensions.Logging;
using TopPos.Service;

namespace TopPos.Kiosk;
// AuthorizationCode: autorizacioni kod sa POS-a (za povraćaj preko banke); null za zapise iz fajla starije verzije.
public record PaymentConfirmation(string UnlockCode, string TransactionNumber, string TidNumber, decimal Amount,
                                  string? AuthorizationCode = null) : QueuedConfirmation;

/// <summary>Trajni red potvrda plaćanja (<c>PotvrdaPlacanja</c>) — <see cref="ConfirmationQueue{T}"/> nad <see cref="PaymentConfirmation"/>.</summary>
public class PaymentConfirmationSender : IDisposable
{
    // Odgovor servera na ponovljenu potvrdu za već evidentiranu uplatu (de-test, 2026-10-09): 400 sa ovom porukom. Obično
    // znači da je odgovor na prvo slanje izgubljen. Poruka je vezana za paket, ne za transakciju: ako je kupac u međuvremenu
    // platio ponovo (druga transakcija), naplaćen je dvaput — zato red to loguje kao Warning.
    internal const string AlreadyRecordedMessage = "je već evidentirana uplata";

    private readonly ConfirmationQueue<PaymentConfirmation> _queue;
    private readonly TopPosServiceClient _serviceClient;
    private readonly UnrecordedPaymentOutbox? _unrecordedPayments;

    /// <param name="unrecordedPayments">Red neevidentiranih uplata za Agenta; null → ishodi potvrda se samo loguju.</param>
    public PaymentConfirmationSender(PaymentConfirmationSenderConfiguration configuration, TopPosServiceClient serviceClient, ILogger logger,
                                     UnrecordedPaymentOutbox? unrecordedPayments = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
        ArgumentNullException.ThrowIfNull(logger);
        _unrecordedPayments = unrecordedPayments;

        _queue = new ConfirmationQueue<PaymentConfirmation>(nameof(PaymentConfirmationSender), "potvrda za placanje",
                                                            configuration.PaymentConfirmationFilename,
                                                            TimeSpan.FromMilliseconds(configuration.ProcessingDelayInMilliseconds ?? 1000),
                                                            Send, Describe, logger, payment => _unrecordedPayments?.RecordExpired(payment));
    }

    /// <summary>
    /// Dodaje potvrdu u listu za slanje i snima listu na disk. Vraća <c>true</c> samo ako je lista upisana na disk;
    /// <c>false</c> znači da potvrda (ako je dodata) postoji samo u memoriji — šalje se dok program radi, ali je
    /// restart pre uspešnog slanja gubi. Pozivalac tada mora da obavesti kupca i podršku.
    /// </summary>
    public Task<bool> AddPaymentConfirmation(PaymentConfirmation confirmation) => _queue.Add(confirmation);

    /// <summary>
    /// Da li za paket sa ovim kodom postoji naplata koju server nije evidentirao: potvrda čeka u listi za slanje, ili ju je
    /// server odbio, a Agent prijavu još nije preuzeo (<see cref="UnrecordedPaymentOutbox"/>). Nova naplata za isti paket
    /// bila bi dupla (RSBG-DE-Test111, 16.12.2026: kupac je posle neuspele potvrde platio ponovo, a server je kasnije odbio obe).
    /// Kod se poredi kao broj (serveru ide <c>int.Parse</c>), pa „0123456“ i „123456“ jesu isti paket.
    /// </summary>
    public async Task<bool> HasPendingPayment(string unlockCode)
    {
        var code = NormalizeCode(unlockCode);
        return await _queue.Any(c => NormalizeCode(c.UnlockCode) == code).ConfigureAwait(false)
               || _unrecordedPayments?.HasUnrecorded(parcelRef => NormalizeCode(parcelRef) == code) == true;
    }

    private static string NormalizeCode(string? code)
    {
        var trimmed = code?.Trim() ?? "";
        return long.TryParse(trimmed, out var number) ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : trimmed;
    }

    /// <summary>Red neevidentiranih uplata za Agenta (<see cref="UnrecordedPaymentOutbox"/>), ili null.</summary>
    public UnrecordedPaymentOutbox? UnrecordedPayments => _unrecordedPayments;

    /// <summary>
    /// Ishod potvrde poslate u toku plaćanja (pre reda): trajno odbijena ili „već evidentirana“ uplata ide u red za Agenta,
    /// a pokušaj se broji uz uplatu.
    /// </summary>
    public void ReportAttempt(PaymentConfirmation payment, ConfirmationSendResult result, int? httpStatus, string? serverMessage)
        => _unrecordedPayments?.Record(payment, result, httpStatus, serverMessage);

    private async Task<ConfirmationSendResult> Send(PaymentConfirmation payment, CancellationToken cancellationToken)
    {
        var (paymentId, error, recoverableError, httpStatus) = await _serviceClient.PaymentConfirmationWithStatus(payment.UnlockCode,
                                                                                                                payment.TransactionNumber,
                                                                                                                payment.Amount,
                                                                                                                payment.TidNumber,
                                                                                                                cancellationToken)
                                                                                    .ConfigureAwait(false);
        var result = Classify(paymentId, error, recoverableError);
        _unrecordedPayments?.Record(payment, result, httpStatus, error);
        return result;
    }

    /// <summary>Ishod slanja iz odgovora <see cref="TopPosServiceClient.PaymentConfirmation"/>.</summary>
    public static ConfirmationSendResult Classify(int? paymentId, string? error, bool recoverableError)
    {
        if (paymentId.HasValue) {
            return ConfirmationSendResult.Delivered;
        }
        if (recoverableError) {
            return ConfirmationSendResult.Retry;
        }
        return error?.Contains(AlreadyRecordedMessage, StringComparison.Ordinal) == true
                ? ConfirmationSendResult.AlreadyDelivered
                : ConfirmationSendResult.Rejected;
    }

    private static string Describe(PaymentConfirmation c)
        => $"potvrda placanja [UnlockCode={c.UnlockCode}, TransactionId={c.TransactionNumber}, Tid={c.TidNumber}, " +
           $"AuthorizationCode={c.AuthorizationCode}, Amount={c.Amount}, CreatedUtc={c.CreatedUtc:O}]";

    public void Dispose() => _queue.Dispose();
}
