using Microsoft.CodeAnalysis;

namespace CSharpCallgraph;

/// <summary>
/// Stable IDs of the form Namespace.Type.Member. Every reference to a symbol (declaration,
/// call site, generic instantiation, extension call) must normalize to the same string,
/// because Scout joins edges to symbols by ID.
/// </summary>
public static class SymbolIds
{
    static readonly SymbolDisplayFormat TypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    static readonly SymbolDisplayFormat ParameterTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    static readonly SymbolDisplayFormat NamespaceFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    public static ISymbol Normalize(ISymbol symbol)
    {
        if (symbol is IMethodSymbol method)
        {
            method = method.ReducedFrom ?? method;
            if (method.AssociatedSymbol is IPropertySymbol or IEventSymbol)
                return Normalize(method.AssociatedSymbol);
            return method.OriginalDefinition;
        }
        return symbol.OriginalDefinition;
    }

    public static string? For(ISymbol symbol)
    {
        symbol = Normalize(symbol);
        return symbol switch
        {
            INamedTypeSymbol type => TypeId(type),
            IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol when symbol.ContainingType is { } owner =>
                $"{TypeId(owner)}.{MemberName(symbol)}{OverloadSuffix(symbol)}",
            _ => null,
        };
    }

    public static string TypeId(INamedTypeSymbol type) => type.OriginalDefinition.ToDisplayString(TypeFormat);

    public static string Namespace(ISymbol symbol) =>
        symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString(NamespaceFormat) : "";

    /// <summary>Fully qualified name without type parameters, used to match config entries.</summary>
    public static string QualifiedName(INamedTypeSymbol type)
    {
        var prefix = type.ContainingType is { } outer ? QualifiedName(outer)
            : Namespace(type) is { Length: > 0 } ns ? ns : null;
        return prefix is null ? type.Name : $"{prefix}.{type.Name}";
    }

    public static string MemberName(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } m => m.ContainingType.Name,
        IMethodSymbol { MethodKind: MethodKind.StaticConstructor } m => $"{m.ContainingType.Name}#static",
        IMethodSymbol { ExplicitInterfaceImplementations: [var impl, ..] } => $"{impl.ContainingType.Name}.{impl.Name}",
        IPropertySymbol { IsIndexer: true } => "this[]",
        IPropertySymbol { ExplicitInterfaceImplementations: [var impl, ..] } => $"{impl.ContainingType.Name}.{impl.Name}",
        IEventSymbol { ExplicitInterfaceImplementations: [var impl, ..] } => $"{impl.ContainingType.Name}.{impl.Name}",
        _ => symbol.Name,
    };

    // Suffix only when the type declares several members under one name, so the common
    // case keeps clean IDs like OrderService.Complete.
    static string OverloadSuffix(ISymbol symbol)
    {
        var parameters = symbol switch
        {
            IMethodSymbol m => m.Parameters,
            IPropertySymbol { IsIndexer: true } p => p.Parameters,
            _ => default,
        };
        if (parameters.IsDefault)
            return "";

        var siblings = symbol.ContainingType.GetMembers(symbol.Name)
            .Count(m => !m.IsImplicitlyDeclared && m.Kind == symbol.Kind);
        if (siblings < 2)
            return "";

        var types = parameters.Select(p => RefPrefix(p.RefKind) + p.Type.ToDisplayString(ParameterTypeFormat));
        return $"({string.Join(",", types)})";
    }

    static string RefPrefix(RefKind kind) => kind switch
    {
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        RefKind.In => "in ",
        RefKind.RefReadOnlyParameter => "ref readonly ",
        _ => "",
    };
}
