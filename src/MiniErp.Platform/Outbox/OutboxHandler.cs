using Microsoft.Extensions.DependencyInjection;

namespace MiniErp.Platform.Outbox;

/// <summary>
/// Does the work of one type of message, after the commit that saved it. BC equivalent: the codeunit a Job
/// Queue Entry runs. It is called in a scope of its own, with the tenant of the message as the current tenant.
/// <para>
/// A message can arrive more than once (after a crash, or when the answer of the other system was lost), so
/// the handler must be idempotent. An exception means that the attempt failed and is repeated later. The
/// handler must obey the cancellation token: it ends the attempt before another dispatcher may take the message.
/// </para>
/// </summary>
public interface IOutboxHandler
{
    Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken);
}

/// <summary>
/// The handler cannot work now for a reason that is not the message's, for example because the other system is down. The
/// message comes back after <paramref name="delay"/> and the attempt does not count, so the handler has to make sure
/// that this cannot go on for ever unnoticed.
/// </summary>
public sealed class OutboxPostponedException(string message, TimeSpan delay) : Exception(message)
{
    public TimeSpan Delay => delay;
}

/// <summary>What a handler gets. The id is the same at every attempt.</summary>
/// <param name="IsLastAttempt">When this attempt fails, the message is failed and waits for someone to restart it.</param>
public sealed record OutboxDelivery(Guid MessageId, string Payload, bool IsLastAttempt);

/// <summary>Which handler takes a type of message.</summary>
internal sealed record OutboxHandlerRegistration(string Type, Func<IServiceProvider, IOutboxHandler> Create);
