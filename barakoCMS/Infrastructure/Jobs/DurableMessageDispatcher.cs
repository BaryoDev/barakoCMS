using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;
using Wolverine;
using Wolverine.Attributes;

namespace barakoCMS.Infrastructure.Jobs;

/// <summary>
/// Wolverine's one handler. It reads the stored message back, builds a scope bound to the
/// envelope's tenant and gives the message to the <see cref="IDurableMessageHandler{TMessage}"/>
/// registered for its type. Public because Wolverine discovers only public handlers, and it takes a
/// scope factory because Wolverine refuses a handler that takes the service provider.
/// </summary>
[WolverineHandler]
public sealed class DurableMessageDispatcher
{
    public async Task Handle(
        DurableMessage message,
        Wolverine.Envelope envelope,
        IServiceScopeFactory scopes,
        ILogger<DurableMessageDispatcher> logger,
        CancellationToken cancellationToken)
    {
        var slug = TenantScopes.SlugFor(envelope.TenantId);

        // A scratch tenant's messages are never run by the background. Whoever runs a scratch run owns what it queued.
        if (ScratchTenants.IsScratch(slug))
        {
            logger.LogDebug(
                "Dropped durable message {MessageType} of scratch tenant {Tenant}: a scratch tenant's messages are not run",
                message.TypeName, barakoCMS.Infrastructure.Logging.LogSafe.Value(slug));
            return;
        }

        var type = Type.GetType(message.TypeName)
            ?? throw new InvalidOperationException("No type is known for a queued durable message.");
        using var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = slug;

        var handlerType = typeof(IDurableMessageHandler<>).MakeGenericType(type);
        var handler = scope.ServiceProvider.GetService(handlerType)
            ?? throw new InvalidOperationException(
                $"No handler is registered for the durable message type {type.Name}.");

        var payload = JsonSerializer.Deserialize(message.Json, type)
            ?? throw new InvalidOperationException("A queued durable message had no body.");

        var context = new DurableMessageContext { Tenant = slug, MessageId = message.MessageId };
        Task call;
        try
        {
            call = (Task)handlerType
                .GetMethod(nameof(IDurableMessageHandler<object>.HandleAsync))!
                .Invoke(handler, [payload, context, cancellationToken])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        await call;
    }
}
