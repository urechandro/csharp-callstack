using Sample.Messaging;

namespace Sample.App.Orders;

/// <summary>Reads orders from storage. Implemented by <see cref="OrderProvider"/>.</summary>
public interface IOrderProvider
{
    Task<Order?> GetOrderAsync(Guid id, CancellationToken cancellationToken);
}

public sealed record Order(Guid Id, string Customer, decimal Total);

public sealed record OrderCompletedMessage(Guid OrderId);

public sealed class QueueOptions
{
    public string OrderQueueName { get; set; } = "orders";
}

public sealed class OrderProvider : IOrderProvider
{
    public Task<Order?> GetOrderAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult<Order?>(new Order(id, "customer", 10m));
}

public sealed class OrderService(IOrderProvider provider, IMessageSender sender, QueueOptions options)
{
    /// <summary>Completes the order and notifies downstream systems.</summary>
    public async Task CompleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var order = await provider.GetOrderAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"order {id} not found");
        await sender.SendMessageAsync(options.OrderQueueName, new OrderCompletedMessage(order.Id), cancellationToken);
    }
}

public sealed class OrderCompletedHandler : IMessageHandler<OrderCompletedMessage>
{
    public Task HandleAsync(OrderCompletedMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class OrderFunctions(IMessageHandler<OrderCompletedMessage> handler)
{
    public Task Run([QueueTrigger("%OrderQueueName%")] string body, CancellationToken cancellationToken) =>
        handler.HandleAsync(new OrderCompletedMessage(Guid.Parse(body)), cancellationToken);
}

public static class Startup
{
    public static void Register(IServiceRegistry services)
    {
        services.AddScoped<IOrderProvider, OrderProvider>();
        services.AddSingleton(typeof(IMessageHandler<OrderCompletedMessage>), typeof(OrderCompletedHandler));
    }
}
