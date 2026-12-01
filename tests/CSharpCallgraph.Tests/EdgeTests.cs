using Microsoft.CodeAnalysis;
using static CSharpCallgraph.Tests.TestCompiler;

namespace CSharpCallgraph.Tests;

public class EdgeTests
{
    const string ProviderCode = """
        namespace Shop;
        public interface IOrderProvider { Order Get(int id); }
        public class Order { public int Id { get; set; } }
        public class OrderProvider : IOrderProvider { public Order Get(int id) => new Order { Id = id }; }
        public class OrderService(IOrderProvider provider)
        {
            public int Complete(int id) => provider.Get(id).Id;
        }
        """;

    [Fact]
    public void CallThroughInterface_TargetsInterfaceMember_AndImplementationLinksBack()
    {
        var output = Analyze(ProviderCode);

        output.AssertEdge("Shop.OrderService.Complete", "Shop.IOrderProvider.Get", EdgeKinds.Calls);
        output.AssertEdge("Shop.OrderProvider.Get", "Shop.IOrderProvider.Get", EdgeKinds.Implements);
        output.AssertEdge("Shop.OrderProvider", "Shop.IOrderProvider", EdgeKinds.Implements);
    }

    [Fact]
    public void PropertyAccess_IsCallEdge()
    {
        var output = Analyze(ProviderCode);

        output.AssertEdge("Shop.OrderService.Complete", "Shop.Order.Id", EdgeKinds.Calls);
    }

    [Fact]
    public void Creation_WithImplicitConstructor_FallsBackToUsesType()
    {
        var output = Analyze(ProviderCode);

        output.AssertEdge("Shop.OrderProvider.Get", "Shop.Order", EdgeKinds.UsesType);
    }

    [Fact]
    public void Creation_WithExplicitConstructor_CallsIt()
    {
        var output = Analyze("""
            namespace Shop;
            public class Cart { public Cart(int size) { } }
            public class Shopper { public Cart Start() => new Cart(3); }
            """);

        output.AssertEdge("Shop.Shopper.Start", "Shop.Cart.Cart", EdgeKinds.Calls);
    }

    [Fact]
    public void SignatureTypes_AreUsesTypeEdges_IncludingGenericArguments()
    {
        var output = Analyze(ProviderCode + "public class Lister { public Task<List<Order>> All() => Task.FromResult(new List<Order>()); }");

        output.AssertEdge("Shop.Lister.All", "Shop.Order", EdgeKinds.UsesType);
    }

    [Fact]
    public void OverridesAndInherits()
    {
        var output = Analyze("""
            namespace Shop;
            public abstract class Processor { public abstract void Process(); }
            public class OrderProcessor : Processor { public override void Process() { } }
            """);

        output.AssertEdge("Shop.OrderProcessor", "Shop.Processor", EdgeKinds.Inherits);
        output.AssertEdge("Shop.OrderProcessor.Process", "Shop.Processor.Process", EdgeKinds.Overrides);
    }

    [Fact]
    public void CallsInsideLambdasAndLocalFunctions_BelongToEnclosingMethod()
    {
        var output = Analyze("""
            namespace Shop;
            public class Audit { public static void Log(string message) { } }
            public class Batch
            {
                public void Run(List<string> items)
                {
                    items.ForEach(i => Audit.Log(i));
                    Finish();
                    void Finish() => Audit.Log("done");
                }
            }
            """);

        output.AssertEdge("Shop.Batch.Run", "Shop.Audit.Log", EdgeKinds.Calls);
    }

    [Fact]
    public void PropertyAccessorBodies_AreWalked()
    {
        var output = Analyze("""
            namespace Shop;
            public static class Clock { public static DateTime Now() => DateTime.UtcNow; }
            public class Session { public bool Expired => Clock.Now() > DateTime.MinValue; }
            """);

        output.AssertEdge("Shop.Session.Expired", "Shop.Clock.Now", EdgeKinds.Calls);
    }

    [Fact]
    public void CallsToExternalCode_AreDropped()
    {
        var output = Analyze("namespace Shop; public class Greeter { public void Hi() => Console.WriteLine(\"hi\"); }");

        Assert.DoesNotContain(output.Edges, e => e.ToId.StartsWith("System."));
    }

    [Fact]
    public void CallsAcrossProjects_Resolve()
    {
        var core = Compile("Core", [("Core/Pricing.cs", "namespace Core; public static class Pricing { public static decimal Vat(decimal x) => x * 0.25m; }")]);
        var app = Compile("App", [("App/Checkout.cs", "namespace App; public class Checkout { public decimal Tax(decimal x) => Core.Pricing.Vat(x); }")],
            [core.ToMetadataReference()]);

        var output = new Analyzer(new CallgraphConfig(), Root).Analyze([
            new ProjectInput("Core", core, false),
            new ProjectInput("App", app, false),
        ]);

        output.AssertEdge("App.Checkout.Tax", "Core.Pricing.Vat", EdgeKinds.Calls);
        Assert.Equal("Core", output.Symbol("Core.Pricing.Vat").Project);
    }

    [Fact]
    public void DiRegistrations_InTopLevelStatements_ProduceBindings()
    {
        const string registry = """
            namespace Di;
            public class Services
            {
                public Services AddScoped<TService, TImpl>() where TImpl : TService => this;
                public Services AddSingleton(Type service, Type implementation) => this;
            }
            public interface IClock;
            public class SystemClock : IClock;
            public interface IRepo<T>;
            public class SqlRepo<T> : IRepo<T>;
            """;
        const string program = """
            var services = new Di.Services();
            services.AddScoped<Di.IClock, Di.SystemClock>();
            services.AddSingleton(typeof(Di.IRepo<>), typeof(Di.SqlRepo<>));
            """;
        var compilation = Compile("App", [("App/Di.cs", registry), ("App/Program.cs", program)], kind: OutputKind.ConsoleApplication);

        var output = new Analyzer(new CallgraphConfig(), Root).Analyze([new ProjectInput("App", compilation, false)]);

        output.AssertEdge("Di.IClock", "Di.SystemClock", EdgeKinds.DiBinds);
        output.AssertEdge("Di.IRepo<T>", "Di.SqlRepo<T>", EdgeKinds.DiBinds);
    }
}
