using System.Net;
using System.Net.Http.Json;
using BuildingBlocks;
using Microsoft.Extensions.Options;
using PaymentService;

namespace DonutSaga.Tests;

public sealed class PaymentProviderTests
{
    [Fact]
    public async Task Stripe_provider_sends_idempotent_payment_intent_request()
    {
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                "provider-test-key",
                request.Headers.GetValues("Idempotency-Key").Single());
            Assert.Equal(
                "Bearer test-secret",
                request.Headers.Authorization?.ToString());
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains("amount=1250", form);
            Assert.Contains("currency=usd", form);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = "pi_test_123",
                    status = "succeeded"
                })
            };
        });
        var provider = CreateStripeProvider(handler);

        var result = await provider.ProcessAsync(
            12.50m,
            "USD",
            "provider-test-key",
            CancellationToken.None);

        Assert.Equal(PaymentStatus.Succeeded, result.Status);
        Assert.Equal("pi_test_123", result.ExternalTransactionId);
    }

    [Fact]
    public async Task Stripe_provider_reports_unknown_outcome_on_transport_failure()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("connection reset"));
        var provider = CreateStripeProvider(handler);

        var result = await provider.ProcessAsync(
            12.50m,
            "USD",
            "provider-test-key",
            CancellationToken.None);

        Assert.Equal(PaymentStatus.PendingReconciliation, result.Status);
        Assert.True(result.IsUnknownOutcome);
    }

    private static StripeTestPaymentProvider CreateStripeProvider(HttpMessageHandler handler)
    {
        var options = Options.Create(new PaymentProviderOptions
        {
            Type = "Stripe",
            Stripe = new StripePaymentProviderOptions
            {
                BaseUrl = "https://stripe.test/",
                SecretKey = "test-secret"
            }
        });
        return new StripeTestPaymentProvider(new HttpClient(handler), options);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
