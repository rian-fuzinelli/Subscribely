using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Polly.Timeout;
using Subscribely.IntegrationTests.Infrastructure;
using Subscribely.IntegrationTests.Infrastructure.Scenario;
using Subscribely.Modules.Payments.Domain;
using Subscribely.Modules.Payments.Features.Charges;
using Subscribely.Modules.Payments.Features.Webhooks;
using Subscribely.Modules.Payments.Gateway;
using Subscribely.Modules.Payments.Persistence;

namespace Subscribely.IntegrationTests.Payments;

/// <summary>O resultado de uma cobrança se perdeu no caminho: timeout do gateway, queda do processo ou webhook não processado.</summary>
public sealed class PaymentRecoveryTests : IAsyncLifetime
{
    private readonly ScriptedGateway _gateway = new();
    private readonly SubscribelyApiFactory _factory;

    public PaymentRecoveryTests(ContainersFixture containers) =>
        _factory = new SubscribelyApiFactory(containers, configureServices: services =>
        {
            services.RemoveAll<IPaymentGateway>();
            services.AddSingleton<IPaymentGateway>(_gateway);
        });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SuccessArrivingAfterAGatewayTimeout_PaysTheInvoice_AndIsNotChargedAgain()
    {
        _gateway.Fail(new TimeoutRejectedException("timeout"));
        var tenant = await ConvertTrialAsync();
        (await tenant.StatusAsync()).ShouldBe("PastDue");
        var charge = await SingleChargeAsync();

        await SendSuccessAsync("evt_late", "ch_late", charge);
        await _factory.DrainOutboxAsync();

        (await SingleChargeAsync()).Status.ShouldBe(ChargeStatus.Succeeded);
        (await tenant.InvoiceAsync(charge.InvoiceId)).GetProperty("status").GetString().ShouldBe("Paid");
        (await tenant.StatusAsync()).ShouldBe("Active");

        _factory.Time.Advance(TimeSpan.FromDays(1));
        (await _factory.RunJobAsync<DunningJob>()).ShouldBe(0);
        _gateway.Keys.Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task ProcessCrashBeforeTheGatewayAnswers_IsResubmittedWithTheSameIdempotencyKey()
    {
        _gateway.Fail(new InvalidOperationException("simulated crash"));
        await ConvertTrialAsync();
        var stuck = await SingleChargeAsync();
        stuck.Status.ShouldBe(ChargeStatus.Pending);
        stuck.GatewayChargeId.ShouldBeNull();

        (await _factory.RunJobAsync<ChargeRecoveryJob>()).ShouldBe(0, "a recent charge may still be in flight");
        _factory.Time.Advance(ChargeRecoveryJob.StaleAfter);
        (await _factory.RunJobAsync<ChargeRecoveryJob>()).ShouldBe(1);

        (await SingleChargeAsync()).GatewayChargeId.ShouldNotBeNull();
        _gateway.Keys.ShouldBe([stuck.IdempotencyKey, stuck.IdempotencyKey]);
    }

    [Fact]
    public async Task RedeliveredWebhook_IsProcessed_WhenTheFirstDeliveryWasSavedButNeverEnqueued()
    {
        var tenant = await ConvertTrialAsync();
        var charge = await SingleChargeAsync();
        var body = SuccessBody("evt_lost", charge.GatewayChargeId!, charge);
        await _factory.WithDbAsync<PaymentsDbContext, int>(db =>
        {
            db.PaymentEvents.Add(PaymentEvent.Receive("fake", "evt_lost", WebhookPayload.Succeeded, body, _factory.Time.GetUtcNow()));
            return db.SaveChangesAsync(Ct);
        });

        await PostAsync(body);

        (await tenant.InvoiceAsync(charge.InvoiceId)).GetProperty("status").GetString().ShouldBe("Paid");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<Journey> ConvertTrialAsync()
    {
        var tenant = await Journey.SignsUpAsync(_factory);
        await tenant.RegistersCardAsync("pm_card_ok");
        _factory.Time.Advance(TimeSpan.FromDays(14));
        await _factory.RunJobAsync<Modules.Billing.Features.Subscriptions.Jobs.TrialExpiryJob>();
        await _factory.DrainOutboxAsync();
        return tenant;
    }

    private Task<Charge> SingleChargeAsync() =>
        _factory.WithDbAsync<PaymentsDbContext, Charge>(db => db.Charges.AsNoTracking().SingleAsync(Ct));

    private string SuccessBody(string eventId, string gatewayChargeId, Charge charge) => JsonSerializer.Serialize(
        new WebhookPayload(eventId, WebhookPayload.Succeeded, _factory.Time.GetUtcNow(), new WebhookChargeData(gatewayChargeId, charge.InvoiceId, charge.AmountCents, null)),
        WebhookPayload.Json);

    private Task SendSuccessAsync(string eventId, string gatewayChargeId, Charge charge) => PostAsync(SuccessBody(eventId, gatewayChargeId, charge));

    private async Task PostAsync(string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/webhooks/payments/fake", UriKind.Relative)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebhookSignature.HeaderName, WebhookSignature.Sign(SubscribelyApiFactory.WebhookSecret, body, _factory.Time.GetUtcNow()));
        (await _factory.CreateClient().SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>Aceita cobranças sem enviar webhook; a próxima chamada pode falhar com a exceção escolhida.</summary>
    private sealed class ScriptedGateway : IPaymentGateway
    {
        private Exception? _next;

        public List<string> Keys { get; } = [];

        public void Fail(Exception exception) => _next = exception;

        public Task<GatewayCharge> CreateChargeAsync(Guid invoiceId, long amountCents, string paymentMethodToken, string idempotencyKey, CancellationToken cancellationToken)
        {
            Keys.Add(idempotencyKey);
            if (Interlocked.Exchange(ref _next, null) is { } failure)
            {
                throw failure;
            }

            return Task.FromResult(new GatewayCharge("ch_" + Keys.Count, "pending"));
        }
    }
}
