using Verso.Application.Webhooks;
using Verso.Domain;
using Verso.Domain.Connections;
using Verso.Domain.Executions;

namespace Verso.UnitTests.Connections;

/// <summary>Event webhooks (ADR 0083): the signature of the Standard Webhooks specification, the repeat schedule and the replaced secret.</summary>
public sealed class WebhookTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private static WebhookDelivery Delivery(string type = WebhookEvents.Failed) => WebhookDelivery.Create(Guid.NewGuid(), type, Guid.NewGuid(), "wf", "{}", Now);

    [Fact]
    public void Signature_matches_the_specifications_published_example()
    {
        Assert.Equal(
            "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=",
            WebhookSignature.Sign("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", "msg_p5jXN8AQM9LWM0D4loKWxJek", 1614265330, "{\"test\": 2432232314}"));
    }

    [Fact]
    public void A_new_secret_is_32_random_bytes_behind_the_prefix()
    {
        var secret = WebhookSignature.NewSecret();

        Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);
        Assert.Equal(32, Convert.FromBase64String(secret["whsec_".Length..]).Length);
        Assert.NotEqual(secret, WebhookSignature.NewSecret());
    }

    [Fact]
    public void A_message_is_tried_eight_times_over_about_45_hours_and_then_given_up()
    {
        var delivery = Delivery();
        var now = Now;
        var waits = new List<double>();
        while (delivery.State == WebhookDeliveryState.Pending)
        {
            delivery.Failed("api.unreachable", null, 5, now);
            if (delivery.State == WebhookDeliveryState.Pending)
            {
                waits.Add((delivery.NextAttemptAt - now).TotalMinutes);
                now = delivery.NextAttemptAt;
            }
        }

        Assert.Equal([1, 5, 30, 120, 360, 720, 1440], waits);
        Assert.Equal(8, delivery.Attempts);
        Assert.Equal(WebhookDelivery.MaxAttempts, delivery.Attempts);
        Assert.Equal(WebhookDeliveryState.GivenUp, delivery.State);
        Assert.InRange((now - Now).TotalHours, 44, 45);
        Assert.True(now < delivery.ExpiresAt); // the schedule fits in the 72 hours
    }

    [Fact]
    public void A_test_message_is_tried_once()
    {
        var delivery = Delivery(WebhookDelivery.TestEvent);
        delivery.Failed("api.timeout", null, 10_000, Now);
        Assert.Equal(WebhookDeliveryState.GivenUp, delivery.State);
    }

    [Fact]
    public void Resending_keeps_the_id_and_body_and_starts_the_attempts_again()
    {
        var delivery = Delivery();
        Assert.Throws<DomainRuleException>(() => delivery.Resend(Now)); // still waiting to be sent
        var (id, body) = (delivery.Id, delivery.Body);
        delivery.Delivered(200, 5, Now);

        var later = Now.AddDays(5);
        delivery.Resend(later);

        Assert.Equal((id, body, 0, WebhookDeliveryState.Pending), (delivery.Id, delivery.Body, delivery.Attempts, delivery.State));
        Assert.Equal((later, later.AddHours(72)), (delivery.NextAttemptAt, delivery.ExpiresAt));
        Assert.Null(delivery.CompletedAt);
    }

    [Fact]
    public void A_replaced_secret_counts_for_24_hours_unless_it_is_ended()
    {
        var webhook = Webhook.Create("k", new WebhookContent("n", "c", "/p", WebhookEvents.Failed, ""), "one", "a", Now);
        Assert.False(webhook.EndPreviousSecret("a", Now));

        webhook.ReplaceSecret("two", "a", Now);
        Assert.Equal(("two", "one", Now.AddHours(24)), (webhook.SecretProtected, webhook.PreviousSecretProtected, webhook.PreviousSecretUntil));

        Assert.True(webhook.EndPreviousSecret("a", Now));
        Assert.Null(webhook.PreviousSecretProtected);
    }

    [Theory]
    [InlineData(ExecutionEventTypes.Succeeded, "run.succeeded")]
    [InlineData(ExecutionEventTypes.Rejected, "run.rejected")]
    [InlineData(ExecutionEventTypes.Failed, "run.failed")]
    [InlineData(ExecutionEventTypes.ApprovalRequested, "run.waiting")]
    [InlineData(ExecutionEventTypes.RetryScheduled, null)]
    [InlineData(ExecutionEventTypes.StepFailed, null)]
    [InlineData(ExecutionEventTypes.EventAwaited, null)]
    [InlineData(ExecutionEventTypes.SignatureRequested, null)]
    public void Only_a_runs_end_and_a_wait_for_a_person_are_sent(string executionEvent, string? expected) =>
        Assert.Equal(expected, WebhookEvents.For(executionEvent));
}
