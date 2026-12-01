using static CSharpCallgraph.Tests.TestCompiler;

namespace CSharpCallgraph.Tests;

public class SymbolIdTests
{
    [Fact]
    public void Method_IdIsNamespaceTypeMember()
    {
        var output = Analyze("namespace Shop.Orders; public class OrderService { public void Complete() { } }");

        var method = output.Symbol("Shop.Orders.OrderService.Complete");
        Assert.Equal("Shop.Orders", method.Package);
        Assert.Equal("Complete", method.Name);
        Assert.Equal("method", method.Kind);
    }

    [Fact]
    public void Overloads_AllGetParameterSuffix_SingleMethodsDoNot()
    {
        var output = Analyze("""
            namespace Shop;
            public class Store
            {
                public void Save(int id) { }
                public void Save(string name, ref int count) { }
                public void Load() { }
            }
            """);

        output.Symbol("Shop.Store.Save(int)");
        output.Symbol("Shop.Store.Save(string,ref int)");
        output.Symbol("Shop.Store.Load");
    }

    [Fact]
    public void Constructor_IsNamedAfterType()
    {
        var output = Analyze("namespace Shop; public class Cart { public Cart(int size) { } }");

        Assert.Equal("ctor", output.Symbol("Shop.Cart.Cart").Kind);
    }

    [Fact]
    public void GenericType_CallsOnConstructedTypeMapToDefinition()
    {
        var output = Analyze("""
            namespace Shop;
            public class Repository<T> { public T? Get(int id) => default; }
            public class Order;
            public class Reader { public Order? Read(Repository<Order> repo) => repo.Get(1); }
            """);

        output.Symbol("Shop.Repository<T>.Get");
        output.AssertEdge("Shop.Reader.Read", "Shop.Repository<T>.Get", EdgeKinds.Calls);
    }

    [Fact]
    public void NestedType_IncludesContainingType()
    {
        var output = Analyze("namespace Shop; public class Outer { public class Inner { public void Run() { } } }");

        output.Symbol("Shop.Outer.Inner.Run");
    }

    [Fact]
    public void ExplicitInterfaceImplementation_IsQualifiedByInterface()
    {
        var output = Analyze("""
            namespace Shop;
            public interface IJob { void Run(); }
            public class Job : IJob { void IJob.Run() { } }
            """);

        output.AssertEdge("Shop.Job.IJob.Run", "Shop.IJob.Run", EdgeKinds.Implements);
    }

    [Fact]
    public void ExtensionMethodCall_MapsToDeclaration()
    {
        var output = Analyze("""
            namespace Shop;
            public static class Money { public static decimal WithVat(this decimal amount) => amount * 1.25m; }
            public class Checkout { public decimal Total(decimal net) => net.WithVat(); }
            """);

        output.AssertEdge("Shop.Checkout.Total", "Shop.Money.WithVat", EdgeKinds.Calls);
    }

    [Fact]
    public void GlobalNamespaceType_HasNoPrefix()
    {
        var output = Analyze("public class Loose { public void Run() { } }");

        Assert.Equal("", output.Symbol("Loose.Run").Package);
    }
}
