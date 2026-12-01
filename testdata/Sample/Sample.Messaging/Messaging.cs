namespace Sample.Messaging;

public interface IMessageSender
{
    Task SendMessageAsync(string queueName, object message, CancellationToken cancellationToken);
}

public interface IMessageHandler<in TMessage>
{
    Task HandleAsync(TMessage message, CancellationToken cancellationToken);
}

[AttributeUsage(AttributeTargets.Parameter)]
public sealed class QueueTriggerAttribute(string queueName) : Attribute
{
    public string QueueName { get; } = queueName;
}

public interface IServiceRegistry;

public static class ServiceRegistryExtensions
{
    public static IServiceRegistry AddScoped<TService, TImplementation>(this IServiceRegistry registry)
        where TImplementation : TService => registry;

    public static IServiceRegistry AddSingleton(this IServiceRegistry registry, Type service, Type implementation) => registry;
}
