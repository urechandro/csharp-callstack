using static CSharpCallgraph.Tests.TestCompiler;

namespace CSharpCallgraph.Tests;

public class MessagingTests
{
    const string Infrastructure = """
        namespace Bus;
        public interface IMessageSender { Task SendMessageAsync(string queueName, object message, CancellationToken ct); }
        public interface IMessageHandler<in T> { Task HandleAsync(T message, CancellationToken ct); }
        [AttributeUsage(AttributeTargets.Parameter)]
        public sealed class QueueTriggerAttribute(string queue) : Attribute;
        public class ServiceBusSender : IMessageSender
        {
            public Task SendMessageAsync(string queueName, object message, CancellationToken ct) => Task.CompletedTask;
        }
        """;

    static readonly CallgraphConfig Config = new()
    {
        Messaging = new MessagingConfig
        {
            Publish = [new PublishPattern { Method = "Bus.IMessageSender.SendMessageAsync", QueueArg = 0, MessageArg = 1 }],
            Handle = [new HandlePattern { Interface = "Bus.IMessageHandler`1", MessageTypeArg = 0 }],
            Trigger = [new TriggerPattern { Attribute = "Bus.QueueTrigger", QueueArg = 0 }],
        },
    };

    static CallgraphOutput AnalyzeWithBus(string code, CallgraphConfig? config = null) =>
        Analyze([("App/Bus.cs", Infrastructure), ("App/Code.cs", code)], config ?? Config);

    [Fact]
    public void SenderAndReceiver_MeetAtTheSameQueue()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public record OrderCompleted(int OrderId);
            public class QueueOptions { public string OrderQueueName { get; set; } = "orders"; }
            public class OrderService(Bus.IMessageSender sender, QueueOptions options)
            {
                public Task Complete(int id) => sender.SendMessageAsync(options.OrderQueueName, new OrderCompleted(id), default);
            }
            public class OrderCompletedHandler : Bus.IMessageHandler<OrderCompleted>
            {
                public Task HandleAsync(OrderCompleted message, CancellationToken ct) => Task.CompletedTask;
            }
            public class OrderFunction
            {
                public Task Run([Bus.QueueTrigger("%OrderQueueName%")] string body) => Task.CompletedTask;
            }
            """);

        output.AssertEdge("Shop.OrderService.Complete", "Shop.OrderCompleted", EdgeKinds.Publishes);
        output.AssertEdge("Shop.OrderService.Complete", "queue:OrderQueueName", EdgeKinds.SendsTo);
        output.AssertEdge("Shop.OrderFunction.Run", "queue:OrderQueueName", EdgeKinds.TriggeredBy);
        output.AssertEdge("Shop.OrderCompletedHandler.HandleAsync", "Shop.OrderCompleted", EdgeKinds.Handles);

        var queue = output.Symbol("queue:OrderQueueName");
        Assert.Equal("queue", queue.Kind);
        Assert.Equal("OrderQueueName", queue.Name);
    }

    [Fact]
    public void SendThroughConcreteSender_MatchesInterfacePattern()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public record Ping;
            public class Pinger(Bus.ServiceBusSender sender)
            {
                public Task Go() => sender.SendMessageAsync("pings", new Ping(), default);
            }
            """);

        output.AssertEdge("Shop.Pinger.Go", "Shop.Ping", EdgeKinds.Publishes);
        output.AssertEdge("Shop.Pinger.Go", "queue:pings", EdgeKinds.SendsTo);
    }

    [Fact]
    public void PrivateFieldQueueName_MatchesPropertyName()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public record Ping;
            public class Pinger(Bus.IMessageSender sender)
            {
                private readonly string _pingQueueName = "p";
                public Task Go() => sender.SendMessageAsync(_pingQueueName, new Ping(), default);
            }
            """);

        output.AssertEdge("Shop.Pinger.Go", "queue:PingQueueName", EdgeKinds.SendsTo);
    }

    [Fact]
    public void ConstantQueueName_UsesItsValue()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public record Ping;
            public static class Queues { public const string Pings = "ping-queue"; }
            public class Pinger(Bus.IMessageSender sender)
            {
                public Task Go() => sender.SendMessageAsync(Queues.Pings, new Ping(), default);
            }
            """);

        output.AssertEdge("Shop.Pinger.Go", "queue:ping-queue", EdgeKinds.SendsTo);
    }

    [Fact]
    public void FixedQueuePattern_AndBatchSends_UseImpliedQueueAndElementType()
    {
        const string sender = """
            namespace Bus2;
            public interface ISender
            {
                Task SendAlertAsync(object msg, CancellationToken ct);
                Task SendAlertsAsync(IEnumerable<object> msgs, CancellationToken ct);
            }
            """;
        var config = new CallgraphConfig
        {
            Messaging = new MessagingConfig
            {
                Publish =
                [
                    new PublishPattern { Method = "Bus2.ISender.SendAlertAsync", Queue = "AlertQueueName", MessageArg = 0 },
                    new PublishPattern { Method = "Bus2.ISender.SendAlertsAsync", Queue = "AlertQueueName", MessageArg = 0 },
                ],
            },
        };

        var output = Analyze([("App/Sender.cs", sender), ("App/Code.cs", """
            namespace Shop;
            public record Alert(string Text);
            public record Batch(int Size);
            public class Alerter(Bus2.ISender sender)
            {
                public Task One() => sender.SendAlertAsync(new Alert("x"), default);
                public Task Many(List<Batch> batches) => sender.SendAlertsAsync(batches, default);
            }
            """)], config);

        output.AssertEdge("Shop.Alerter.One", "Shop.Alert", EdgeKinds.Publishes);
        output.AssertEdge("Shop.Alerter.One", "queue:AlertQueueName", EdgeKinds.SendsTo);
        output.AssertEdge("Shop.Alerter.Many", "Shop.Batch", EdgeKinds.Publishes);
        output.AssertEdge("Shop.Alerter.Many", "queue:AlertQueueName", EdgeKinds.SendsTo);
    }

    [Fact]
    public void UntypedMessageOrLocalQueueName_SkipEdgesWithDiagnostics()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public class Resender(Bus.IMessageSender sender)
            {
                public Task Resend(object message, string queueName) => sender.SendMessageAsync(queueName, message, default);
            }
            """);

        Assert.DoesNotContain(output.Edges, e => e.Kind is EdgeKinds.Publishes or EdgeKinds.SendsTo);
        Assert.Contains(output.Diagnostics, d => d.Message.Contains("message argument has no concrete static type"));
        Assert.Contains(output.Diagnostics, d => d.Message.Contains("queue name is not a constant"));
    }

    [Fact]
    public void HandlerInheritedFromGenericBase_HandlesFromConcreteType()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public record Refund;
            public abstract class HandlerBase<T> : Bus.IMessageHandler<T>
            {
                public Task HandleAsync(T message, CancellationToken ct) => Task.CompletedTask;
            }
            public class RefundHandler : HandlerBase<Refund>;
            """);

        output.AssertEdge("Shop.RefundHandler", "Shop.Refund", EdgeKinds.Handles);
    }

    [Fact]
    public void WithoutConfig_NoMessagingEdges()
    {
        var output = AnalyzeWithBus("""
            namespace Shop;
            public record Ping;
            public class Pinger(Bus.IMessageSender sender) { public Task Go() => sender.SendMessageAsync("p", new Ping(), default); }
            """, new CallgraphConfig());

        Assert.DoesNotContain(output.Edges, e => e.Kind is EdgeKinds.Publishes or EdgeKinds.SendsTo or EdgeKinds.Handles or EdgeKinds.TriggeredBy);
        Assert.DoesNotContain(output.Symbols, s => s.Kind == "queue");
    }
}
