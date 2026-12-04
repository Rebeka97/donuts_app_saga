using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace PaymentService;

public sealed class PaymentProviderOptions
{
    public const string SectionName = "PaymentProvider";

    public string Type { get; set; } = "Fake";
    public StripePaymentProviderOptions Stripe { get; set; } = new();
}

public sealed class StripePaymentProviderOptions
{
    public string BaseUrl { get; set; } = "https://api.stripe.com";
    public string? SecretKey { get; set; }
    public string PaymentMethodId { get; set; } = "pm_card_visa";
}

public sealed record PaymentProviderResult(
    string? ExternalTransactionId,
    PaymentStatus Status,
    ErrorKind? ErrorKind,
    string? FailureReason,
    bool IsUnknownOutcome = false);

public interface IPaymentProvider
{
    Task<PaymentProviderResult> ProcessAsync(
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<PaymentProviderResult?> GetStatusAsync(
        string? externalTransactionId,
        string idempotencyKey,
        decimal amount,
        string currency,
        CancellationToken cancellationToken);

    Task<PaymentProviderResult> CancelAsync(
        string externalTransactionId,
        string idempotencyKey,
        CancellationToken cancellationToken);
}

public sealed class FakePaymentProvider : IPaymentProvider
{
    private readonly Dictionary<string, PaymentProviderResult> _byIdempotencyKey = new();
    private readonly object _gate = new();

    public Task<PaymentProviderResult> ProcessAsync(
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_byIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
                return Task.FromResult(existing);

            var result = new PaymentProviderResult(
                $"psp_test_{Guid.NewGuid():N}"[..20],
                PaymentStatus.Succeeded,
                null,
                null);
            _byIdempotencyKey.Add(idempotencyKey, result);
            return Task.FromResult(result);
        }
    }

    public Task<PaymentProviderResult?> GetStatusAsync(
        string? externalTransactionId,
        string idempotencyKey,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _byIdempotencyKey.TryGetValue(idempotencyKey, out var result);
            return Task.FromResult<PaymentProviderResult?>(result);
        }
    }

    public Task<PaymentProviderResult> CancelAsync(
        string externalTransactionId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var result = new PaymentProviderResult(
                externalTransactionId,
                PaymentStatus.Cancelled,
                null,
                null);
            _byIdempotencyKey[idempotencyKey] = result;
            return Task.FromResult(result);
        }
    }
}

public sealed class StripeTestPaymentProvider : IPaymentProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly StripePaymentProviderOptions _options;

    public StripeTestPaymentProvider(
        HttpClient httpClient,
        IOptions<PaymentProviderOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value.Stripe;
        _httpClient.BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
    }

    public async Task<PaymentProviderResult> ProcessAsync(
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/payment_intents");
        AddAuthentication(request);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["amount"] = decimal.ToInt64(decimal.Round(amount * 100, 0, MidpointRounding.ToEven))
                .ToString(CultureInfo.InvariantCulture),
            ["currency"] = currency.ToLowerInvariant(),
            ["payment_method"] = _options.PaymentMethodId,
            ["confirm"] = "true"
        });

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<StripePaymentIntent>(
                JsonOptions,
                cancellationToken);
            return MapResponse(response.StatusCode, body);
        }
        catch (HttpRequestException exception)
        {
            return new PaymentProviderResult(
                null,
                PaymentStatus.PendingReconciliation,
                ErrorKind.Transient,
                $"Stripe outcome is unknown after a transport failure: {exception.Message}",
                IsUnknownOutcome: true);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new PaymentProviderResult(
                null,
                PaymentStatus.PendingReconciliation,
                ErrorKind.Transient,
                $"Stripe outcome is unknown after a request timeout: {exception.Message}",
                IsUnknownOutcome: true);
        }
    }

    public async Task<PaymentProviderResult?> GetStatusAsync(
        string? externalTransactionId,
        string idempotencyKey,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(externalTransactionId) ||
            externalTransactionId.StartsWith("pending:", StringComparison.Ordinal))
        {
            return await ProcessAsync(amount, currency, idempotencyKey, cancellationToken);
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"v1/payment_intents/{Uri.EscapeDataString(externalTransactionId)}");
            AddAuthentication(request);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<StripePaymentIntent>(
                JsonOptions,
                cancellationToken);
            return MapResponse(response.StatusCode, body);
        }
        catch (HttpRequestException exception)
        {
            return UnknownOutcome($"Stripe status inquiry failed: {exception.Message}");
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return UnknownOutcome($"Stripe status inquiry timed out: {exception.Message}");
        }
    }

    public async Task<PaymentProviderResult> CancelAsync(
        string externalTransactionId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        try
        {
            using var inquiry = new HttpRequestMessage(
                HttpMethod.Get,
                $"v1/payment_intents/{Uri.EscapeDataString(externalTransactionId)}");
            AddAuthentication(inquiry);
            using var inquiryResponse = await _httpClient.SendAsync(inquiry, cancellationToken);
            var intent = await inquiryResponse.Content.ReadFromJsonAsync<StripePaymentIntent>(
                JsonOptions,
                cancellationToken);
            var status = MapResponse(inquiryResponse.StatusCode, intent);
            if (status.Status == PaymentStatus.PendingReconciliation &&
                intent?.Status == "processing")
                return status;
            if (status.Status == PaymentStatus.Failed)
                return status;
            if (status.Status == PaymentStatus.Cancelled)
                return status;

            if (status.Status == PaymentStatus.Succeeded)
            {
                using var refund = new HttpRequestMessage(HttpMethod.Post, "v1/refunds");
                AddAuthentication(refund);
                refund.Headers.Add("Idempotency-Key", idempotencyKey);
                refund.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["payment_intent"] = externalTransactionId
                });
                using var refundResponse = await _httpClient.SendAsync(refund, cancellationToken);
                var refundBody = await refundResponse.Content.ReadFromJsonAsync<StripeRefund>(
                    JsonOptions,
                    cancellationToken);
                if (refundBody?.Status == "succeeded" &&
                    (int)refundResponse.StatusCode is >= 200 and < 300)
                {
                    return new PaymentProviderResult(
                        externalTransactionId,
                        PaymentStatus.Cancelled,
                        null,
                        "Stripe refund was confirmed.");
                }

                return UnknownOutcome(
                    $"Stripe refund could not be confirmed (HTTP {(int)refundResponse.StatusCode}).");
            }

            using var cancel = new HttpRequestMessage(
                HttpMethod.Post,
                $"v1/payment_intents/{Uri.EscapeDataString(externalTransactionId)}/cancel");
            AddAuthentication(cancel);
            cancel.Headers.Add("Idempotency-Key", idempotencyKey);
            using var cancelResponse = await _httpClient.SendAsync(cancel, cancellationToken);
            var cancelBody = await cancelResponse.Content.ReadFromJsonAsync<StripePaymentIntent>(
                JsonOptions,
                cancellationToken);
            return MapResponse(cancelResponse.StatusCode, cancelBody);
        }
        catch (HttpRequestException exception)
        {
            return UnknownOutcome($"Stripe cancellation outcome is unknown: {exception.Message}");
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return UnknownOutcome($"Stripe cancellation timed out: {exception.Message}");
        }
    }

    private void AddAuthentication(HttpRequestMessage request)
    {
        if (string.IsNullOrWhiteSpace(_options.SecretKey))
        {
            throw new InvalidOperationException(
                "PaymentProvider:Stripe:SecretKey is required when the Stripe test provider is enabled.");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.SecretKey);
    }

    private static PaymentProviderResult UnknownOutcome(string reason) =>
        new(null, PaymentStatus.PendingReconciliation, ErrorKind.Transient, reason, IsUnknownOutcome: true);

    private static PaymentProviderResult MapResponse(HttpStatusCode statusCode, StripePaymentIntent? response)
    {
        if (response is null)
        {
            return new PaymentProviderResult(
                null,
                PaymentStatus.PendingReconciliation,
                ErrorKind.Transient,
                "Stripe returned an empty payment response.",
                IsUnknownOutcome: true);
        }

        var transactionId = response.Id;
        return response.Status switch
        {
            "succeeded" => new PaymentProviderResult(
                transactionId,
                PaymentStatus.Succeeded,
                null,
                null),
            "canceled" => new PaymentProviderResult(
                transactionId,
                PaymentStatus.Cancelled,
                null,
                null),
            "requires_payment_method" when statusCode == HttpStatusCode.OK =>
                new PaymentProviderResult(
                    transactionId,
                    PaymentStatus.Failed,
                    ErrorKind.PermanentBusinessError,
                    response.LastPaymentError?.Message ?? "Stripe declined the test payment."),
            "requires_action" or "processing" or "requires_confirmation" or "requires_capture" =>
                new PaymentProviderResult(
                    transactionId,
                    PaymentStatus.PendingReconciliation,
                    ErrorKind.Transient,
                    $"Stripe payment is still in '{response.Status}' state."),
            _ when (int)statusCode >= 500 =>
                new PaymentProviderResult(
                    transactionId,
                    PaymentStatus.PendingReconciliation,
                    ErrorKind.Transient,
                    $"Stripe returned HTTP {(int)statusCode}; outcome must be reconciled.",
                    IsUnknownOutcome: true),
            _ => new PaymentProviderResult(
                transactionId,
                PaymentStatus.Failed,
                ErrorKind.PermanentBusinessError,
                response.LastPaymentError?.Message ?? $"Stripe rejected the payment ({response.Status}).")
        };
    }

    private sealed record StripePaymentIntent(
        string Id,
        string Status,
        StripeError? LastPaymentError);

    private sealed record StripeRefund(string Id, string Status);

    private sealed record StripeError(string Message);
}
