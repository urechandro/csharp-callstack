using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpCallgraph;

public sealed record ProjectInput(string Name, Compilation Compilation, bool IsTest);

/// <summary>
/// Turns compilations into symbols and edges. Independent of MSBuild so tests can feed it
/// in-memory compilations.
/// </summary>
public sealed class Analyzer(CallgraphConfig config, string root)
{
    public const string QueuePrefix = "queue:";

    readonly SourceFiles _files = new(root);
    readonly Dictionary<string, OutputSymbol> _symbols = new(StringComparer.Ordinal);
    readonly List<(ISymbol Symbol, SyntaxNode Declaration, ProjectInput Project)> _declared = [];
    readonly HashSet<OutputEdge> _edges = [];
    readonly List<OutputDiagnostic> _diagnostics = [];
    readonly Dictionary<SyntaxTree, SemanticModel> _models = [];
    readonly Dictionary<SyntaxTree, bool> _generatedTrees = [];

    public CallgraphOutput Analyze(
        IReadOnlyList<ProjectInput> projects,
        string? solution = null,
        IEnumerable<OutputDiagnostic>? loadDiagnostics = null)
    {
        _diagnostics.AddRange(loadDiagnostics ?? []);

        // Symbols first, across all projects: edge targets are checked against the full set.
        foreach (var project in projects)
        {
            ReportDeclarationErrors(project);
            CollectNamespace(project.Compilation.Assembly.GlobalNamespace, project);
        }

        foreach (var (symbol, declaration, project) in _declared)
        {
            if (symbol is INamedTypeSymbol type)
                TypeEdges(type);
            else
                MemberEdges(symbol, declaration, project);
        }

        foreach (var project in projects)
            DiBindings(project);

        return new CallgraphOutput
        {
            Solution = solution,
            Symbols = [.. _symbols.Values.OrderBy(s => s.Id, StringComparer.Ordinal)],
            Edges = [.. _edges
                .Where(e => _symbols.ContainsKey(e.FromId) && _symbols.ContainsKey(e.ToId))
                .OrderBy(e => e.FromId, StringComparer.Ordinal)
                .ThenBy(e => e.ToId, StringComparer.Ordinal)
                .ThenBy(e => e.Kind, StringComparer.Ordinal)],
            Diagnostics = [.. _diagnostics.Distinct()],
        };
    }

    public static bool IsTestProject(Compilation compilation) =>
        compilation.ReferencedAssemblyNames.Any(a => a.Name is
            "xunit.core" or "xunit.v3.core" or "nunit.framework" or "TUnit.Core"
            or "Microsoft.VisualStudio.TestPlatform.TestFramework");

    // ---- symbols -------------------------------------------------------------------------

    void CollectNamespace(INamespaceSymbol ns, ProjectInput project)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol child)
                CollectNamespace(child, project);
            else if (member is INamedTypeSymbol type)
                CollectType(type, project);
        }
    }

    void CollectType(INamedTypeSymbol type, ProjectInput project)
    {
        if (type.IsImplicitlyDeclared || !AddSymbol(type, project))
            return;

        foreach (var member in type.GetMembers())
        {
            if (member is INamedTypeSymbol nested)
                CollectType(nested, project);
            else if (ShouldEmit(member))
                AddSymbol(member, project);
        }
    }

    static bool ShouldEmit(ISymbol member) => member switch
    {
        IMethodSymbol m => !m.IsImplicitlyDeclared && m.MethodKind is MethodKind.Ordinary or MethodKind.Constructor
            or MethodKind.Conversion or MethodKind.UserDefinedOperator or MethodKind.ExplicitInterfaceImplementation,
        // Positional record properties are synthesized but declared by the record's parameter list.
        IPropertySymbol p => !p.IsImplicitlyDeclared || (p.ContainingType.IsRecord && p.DeclaringSyntaxReferences.Length > 0),
        IFieldSymbol f => !f.IsImplicitlyDeclared && f.AssociatedSymbol is null
            && (f.IsConst || f.DeclaredAccessibility != Accessibility.Private),
        IEventSymbol e => !e.IsImplicitlyDeclared,
        _ => false,
    };

    bool AddSymbol(ISymbol symbol, ProjectInput project)
    {
        var declaration = PickDeclaration(symbol);
        if (declaration is null || SymbolIds.For(symbol) is not { } id || _symbols.ContainsKey(id))
            return false;

        var span = SpanNode(declaration, symbol).GetLocation().GetLineSpan();
        var file = SourceFiles.Normalize(declaration.SyntaxTree.FilePath);
        var start = span.StartLinePosition.Line + 1;
        var end = span.EndLinePosition.Line + 1;

        _symbols[id] = new OutputSymbol
        {
            Id = id,
            Package = SymbolIds.Namespace(symbol),
            Name = symbol is INamedTypeSymbol ? symbol.Name : SymbolIds.MemberName(symbol),
            Kind = KindOf(symbol),
            Signature = SignatureOf(symbol, declaration),
            Docstring = DocComments.For(symbol),
            File = file,
            LineStart = start,
            LineEnd = end,
            Body = $"/* {Path.GetFileName(file)}:{start}-{end} */",
            Project = project.Name,
            Generated = IsGenerated(declaration.SyntaxTree) || SourceFiles.HasGeneratedCodeAttribute(symbol),
            Test = project.IsTest,
        };
        _declared.Add((symbol, declaration, project));
        return true;
    }

    // Partial types: prefer the hand-written part over Designer/generated parts.
    SyntaxNode? PickDeclaration(ISymbol symbol)
    {
        var refs = symbol.DeclaringSyntaxReferences.Where(r => _files.IsIndexed(r.SyntaxTree)).ToList();
        if (refs.Count == 0)
            return null;
        return (refs.FirstOrDefault(r => !IsGenerated(r.SyntaxTree)) ?? refs[0]).GetSyntax();
    }

    static SyntaxNode SpanNode(SyntaxNode declaration, ISymbol symbol) => declaration switch
    {
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field } => field,
        TypeDeclarationSyntax { ParameterList: { } parameters } when symbol is IMethodSymbol => parameters,
        _ => declaration,
    };

    static string SignatureOf(ISymbol symbol, SyntaxNode declaration)
    {
        // A primary constructor's declaration is the type itself.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } && declaration is TypeDeclarationSyntax type)
            return $"{AccessibilityText(symbol)}{type.Identifier.Text}{Signatures.For(type.ParameterList!)}";
        return Signatures.For(declaration);
    }

    static string AccessibilityText(ISymbol symbol) => symbol.DeclaredAccessibility switch
    {
        Accessibility.Public => "public ",
        Accessibility.Internal => "internal ",
        Accessibility.Protected => "protected ",
        Accessibility.Private => "private ",
        _ => "",
    };

    static string KindOf(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol { IsRecord: true } => "record",
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => "class",
        },
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "ctor",
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol { IsConst: true } => "const",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        _ => "unknown",
    };

    bool IsGenerated(SyntaxTree tree)
    {
        if (!_generatedTrees.TryGetValue(tree, out var generated))
            _generatedTrees[tree] = generated = SourceFiles.IsGenerated(tree);
        return generated;
    }

    void ReportDeclarationErrors(ProjectInput project)
    {
        var errors = project.Compilation.GetDeclarationDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (errors.Count == 0)
            return;
        var examples = string.Join("; ", errors.Take(3).Select(e => e.GetMessage()));
        _diagnostics.Add(new("warning", project.Name,
            $"{errors.Count} declaration errors; edges may be incomplete (is the project restored?). First: {examples}"));
    }

    // ---- edges ---------------------------------------------------------------------------

    void Edge(string? from, string? to, string kind)
    {
        if (from is not null && to is not null)
            _edges.Add(new OutputEdge(from, to, kind));
    }

    void Edge(ISymbol from, ISymbol to, string kind) => Edge(SymbolIds.For(from), SymbolIds.For(to), kind);

    void TypeEdges(INamedTypeSymbol type)
    {
        var id = SymbolIds.TypeId(type);
        if (type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
            Edge(id, SymbolIds.TypeId(baseType), EdgeKinds.Inherits);

        foreach (var iface in type.Interfaces)
            Edge(id, SymbolIds.TypeId(iface), type.TypeKind == TypeKind.Interface ? EdgeKinds.Inherits : EdgeKinds.Implements);

        if (type.TypeKind != TypeKind.Interface)
        {
            foreach (var iface in type.AllInterfaces)
            {
                foreach (var member in iface.GetMembers())
                {
                    if (member is IMethodSymbol { AssociatedSymbol: not null })
                        continue;
                    if (type.FindImplementationForInterfaceMember(member) is { } impl
                        && SymbolEqualityComparer.Default.Equals(impl.ContainingType.OriginalDefinition, type.OriginalDefinition))
                        Edge(impl, member, EdgeKinds.Implements);
                }
            }
        }

        Handlers(type, id);
    }

    void Handlers(INamedTypeSymbol type, string typeId)
    {
        foreach (var pattern in config.Messaging.Handle)
        {
            foreach (var iface in type.AllInterfaces.Where(i => NameMatches(i, pattern.Interface)))
            {
                if (iface.TypeArguments.ElementAtOrDefault(pattern.MessageTypeArg) is not INamedTypeSymbol message)
                    continue;

                var implementations = iface.GetMembers().OfType<IMethodSymbol>()
                    .Select(m => type.FindImplementationForInterfaceMember(m))
                    .OfType<IMethodSymbol>()
                    .Where(m => SymbolEqualityComparer.Default.Equals(m.ContainingType.OriginalDefinition, type.OriginalDefinition))
                    .ToList();

                if (implementations.Count == 0)
                    Edge(typeId, SymbolIds.TypeId(message), EdgeKinds.Handles);
                foreach (var implementation in implementations)
                    Edge(implementation, message, EdgeKinds.Handles);
            }
        }
    }

    void MemberEdges(ISymbol symbol, SyntaxNode declaration, ProjectInput project)
    {
        var owner = SymbolIds.For(symbol);

        ISymbol? overridden = symbol switch
        {
            IMethodSymbol m => m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null,
        };
        if (overridden is not null)
            Edge(symbol, overridden, EdgeKinds.Overrides);

        foreach (var used in SignatureTypes(symbol).SelectMany(NamedTypes))
            Edge(owner, SymbolIds.TypeId(used), EdgeKinds.UsesType);

        if (symbol is IMethodSymbol method)
            Triggers(method, owner);

        foreach (var bodyRoot in BodyRoots(declaration, symbol))
        {
            if (Model(project, bodyRoot.SyntaxTree).GetOperation(bodyRoot) is not { } operation)
                continue;
            foreach (var op in operation.DescendantsAndSelf())
                Visit(owner, op);
        }
    }

    static IEnumerable<ITypeSymbol> SignatureTypes(ISymbol symbol) => symbol switch
    {
        IMethodSymbol m => m.Parameters.Select(p => p.Type).Prepend(m.ReturnType),
        IPropertySymbol p => p.Parameters.Select(x => x.Type).Prepend(p.Type),
        IFieldSymbol f => [f.Type],
        IEventSymbol e => [e.Type],
        _ => [],
    };

    static IEnumerable<INamedTypeSymbol> NamedTypes(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                foreach (var inner in NamedTypes(array.ElementType))
                    yield return inner;
                break;
            case INamedTypeSymbol named:
                yield return named;
                foreach (var argument in named.TypeArguments)
                    foreach (var inner in NamedTypes(argument))
                        yield return inner;
                break;
        }
    }

    static IEnumerable<SyntaxNode> BodyRoots(SyntaxNode declaration, ISymbol symbol)
    {
        switch (declaration)
        {
            case BaseMethodDeclarationSyntax method:
                yield return method;
                break;
            case BasePropertyDeclarationSyntax property:
                foreach (var accessor in property.AccessorList?.Accessors ?? [])
                    yield return accessor;
                if (property is PropertyDeclarationSyntax { ExpressionBody: { } propertyArrow })
                    yield return propertyArrow;
                if (property is PropertyDeclarationSyntax { Initializer: { } initializer })
                    yield return initializer;
                if (property is IndexerDeclarationSyntax { ExpressionBody: { } indexerArrow })
                    yield return indexerArrow;
                break;
            case VariableDeclaratorSyntax { Initializer: { } fieldInitializer }:
                yield return fieldInitializer;
                break;
            case TypeDeclarationSyntax { BaseList: { } baseList } when symbol is IMethodSymbol:
                foreach (var baseCall in baseList.Types.OfType<PrimaryConstructorBaseTypeSyntax>())
                    yield return baseCall;
                break;
        }
    }

    void Visit(string? owner, IOperation op)
    {
        switch (op)
        {
            case IInvocationOperation invocation:
                Edge(owner, SymbolIds.For(invocation.TargetMethod), EdgeKinds.Calls);
                Publish(owner, invocation);
                break;
            case IObjectCreationOperation { Constructor: { } ctor } creation:
                // Implicit constructors are not symbols; point at the type so the creation site is still found.
                if (SymbolIds.For(ctor) is { } ctorId && _symbols.ContainsKey(ctorId))
                    Edge(owner, ctorId, EdgeKinds.Calls);
                else if (creation.Type is INamedTypeSymbol created)
                    Edge(owner, SymbolIds.TypeId(created), EdgeKinds.UsesType);
                break;
            case IPropertyReferenceOperation property:
                Edge(owner, SymbolIds.For(property.Property), EdgeKinds.Calls);
                break;
            case IMethodReferenceOperation methodReference:
                Edge(owner, SymbolIds.For(methodReference.Method), EdgeKinds.Calls);
                break;
        }
    }

    SemanticModel Model(ProjectInput project, SyntaxTree tree)
    {
        if (!_models.TryGetValue(tree, out var model))
            _models[tree] = model = project.Compilation.GetSemanticModel(tree);
        return model;
    }

    // ---- messaging -----------------------------------------------------------------------

    void Publish(string? owner, IInvocationOperation invocation)
    {
        if (owner is null || config.Messaging.Publish.Count == 0)
            return;
        var pattern = MatchPublish(invocation.TargetMethod);
        if (pattern is null)
            return;

        var location = LocationText(invocation.Syntax);
        IOperation? Argument(int ordinal) =>
            invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == ordinal)?.Value;

        if (MessageType(Unwrap(Argument(pattern.MessageArg))?.Type) is { } message)
            Edge(owner, SymbolIds.TypeId(message), EdgeKinds.Publishes);
        else
            _diagnostics.Add(new("info", null, $"{location}: message argument has no concrete static type; publishes edge skipped"));

        if (pattern.Queue is { } fixedQueue)
            Edge(owner, AddQueue(fixedQueue), EdgeKinds.SendsTo);
        else if (pattern.QueueArg is not { } queueArg)
            return;
        else if (QueueName(Argument(queueArg)) is { } queue)
            Edge(owner, AddQueue(queue), EdgeKinds.SendsTo);
        else
            _diagnostics.Add(new("info", null, $"{location}: queue name is not a constant or member access; sends_to edge skipped"));
    }

    // Batch sends pass a collection; the message is its element type.
    static INamedTypeSymbol? MessageType(ITypeSymbol? type)
    {
        if (type is IArrayTypeSymbol array)
            type = array.ElementType;
        else if (type is INamedTypeSymbol { TypeArguments: [var element] } generic
                 && generic.SpecialType != SpecialType.System_String
                 && generic.AllInterfaces.Append(generic).Any(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T))
            type = element;
        return type is INamedTypeSymbol { SpecialType: not SpecialType.System_Object } named ? named : null;
    }

    PublishPattern? MatchPublish(IMethodSymbol target)
    {
        var method = (target.ReducedFrom ?? target).OriginalDefinition;
        var candidates = new List<IMethodSymbol> { method };
        candidates.AddRange(method.ExplicitInterfaceImplementations);
        foreach (var iface in method.ContainingType.AllInterfaces)
        {
            foreach (var member in iface.GetMembers(method.Name).OfType<IMethodSymbol>())
            {
                if (SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member)?.OriginalDefinition, method))
                    candidates.Add(member);
            }
        }

        return config.Messaging.Publish.FirstOrDefault(p => candidates.Any(c =>
            $"{SymbolIds.QualifiedName(c.ContainingType)}.{c.Name}" == p.Method));
    }

    void Triggers(IMethodSymbol method, string? owner)
    {
        if (owner is null || config.Messaging.Trigger.Count == 0)
            return;
        var attributes = method.GetAttributes().Concat(method.Parameters.SelectMany(p => p.GetAttributes()));
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeClass is not { } attributeClass)
                continue;
            foreach (var pattern in config.Messaging.Trigger.Where(t => NameMatches(attributeClass, t.Attribute)))
            {
                if (attribute.ConstructorArguments.ElementAtOrDefault(pattern.QueueArg).Value is string queue)
                    Edge(owner, AddQueue(queue), EdgeKinds.TriggeredBy);
            }
        }
    }

    // A member access resolves to its name, so options.OrderQueueName on the sending side
    // meets [Trigger("%OrderQueueName%")] on the receiving side.
    static string? QueueName(IOperation? operation)
    {
        operation = Unwrap(operation);
        if (operation?.ConstantValue is { HasValue: true, Value: string constant })
            return constant;
        return operation switch
        {
            IPropertyReferenceOperation p => p.Property.Name,
            IFieldReferenceOperation f => FieldToPropertyName(f.Field.Name),
            _ => null,
        };
    }

    // _orderQueueName copied from options.OrderQueueName should land on the same queue.
    static string FieldToPropertyName(string name)
    {
        var trimmed = name.TrimStart('_');
        return trimmed.Length == 0 ? name : char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }

    string AddQueue(string rawName)
    {
        var name = rawName.Trim('%');
        var id = QueuePrefix + name;
        _symbols.TryAdd(id, new OutputSymbol
        {
            Id = id,
            Package = "queues",
            Name = name,
            Kind = "queue",
            Signature = $"queue {name}",
            File = "",
        });
        return id;
    }

    static IOperation? Unwrap(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;
        return operation;
    }

    static bool NameMatches(INamedTypeSymbol type, string configured)
    {
        var name = SymbolIds.QualifiedName(type.OriginalDefinition);
        var expected = configured.Split('`')[0];
        return name == expected || name == expected + "Attribute";
    }

    static string LocationText(SyntaxNode node)
    {
        var span = node.GetLocation().GetLineSpan();
        return $"{SourceFiles.Normalize(span.Path)}:{span.StartLinePosition.Line + 1}";
    }

    // ---- dependency injection ------------------------------------------------------------

    // Registrations usually live in top-level Program.cs code, which has no emitted owner
    // symbol, so this scans every indexed tree rather than walking member bodies.
    void DiBindings(ProjectInput project)
    {
        var methods = config.DiMethods.ToHashSet(StringComparer.Ordinal);
        foreach (var tree in project.Compilation.SyntaxTrees.Where(_files.IsIndexed))
        {
            var model = Model(project, tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (InvokedName(invocation.Expression) is not { } name || !methods.Contains(name))
                    continue;
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                    continue;

                if (method.TypeArguments is [INamedTypeSymbol service, INamedTypeSymbol implementation])
                {
                    Edge(SymbolIds.TypeId(service), SymbolIds.TypeId(implementation), EdgeKinds.DiBinds);
                    continue;
                }

                var typeofs = invocation.ArgumentList.Arguments
                    .Select(a => a.Expression)
                    .OfType<TypeOfExpressionSyntax>()
                    .Select(t => model.GetTypeInfo(t.Type).Type)
                    .OfType<INamedTypeSymbol>()
                    .ToList();
                if (typeofs is [var serviceType, var implementationType])
                    Edge(SymbolIds.TypeId(serviceType), SymbolIds.TypeId(implementationType), EdgeKinds.DiBinds);
            }
        }
    }

    static string? InvokedName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        SimpleNameSyntax simple => simple.Identifier.Text,
        _ => null,
    };
}
