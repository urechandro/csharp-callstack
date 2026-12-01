using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpCallgraph;

/// <summary>
/// Declaration text without bodies or comments, on one line. Attributes are kept because
/// routes, [Authorize] and trigger bindings live there and full-text search needs them.
/// </summary>
public static class Signatures
{
    const int MaxLength = 500;

    public static string For(SyntaxNode declaration)
    {
        var text = declaration switch
        {
            BaseTypeDeclarationSyntax t => Until(t, t.OpenBraceToken.Span.IsEmpty ? Semicolon(t) : t.OpenBraceToken),
            DelegateDeclarationSyntax d => Until(d, d.SemicolonToken),
            BaseMethodDeclarationSyntax m => Until(m, FirstToken(m.Body) ?? FirstToken(m.ExpressionBody) ?? m.SemicolonToken),
            BasePropertyDeclarationSyntax p => PropertyText(p),
            VariableDeclaratorSyntax v => VariableText(v),
            EnumMemberDeclarationSyntax e => Until(e, null),
            ParameterSyntax p => Until(p, null),
            _ => Until(declaration, null),
        };
        return text.Length <= MaxLength ? text : text[..MaxLength] + "…";
    }

    static string PropertyText(BasePropertyDeclarationSyntax property)
    {
        var expressionBody = property switch
        {
            PropertyDeclarationSyntax p => p.ExpressionBody,
            IndexerDeclarationSyntax i => i.ExpressionBody,
            _ => null,
        };
        if (expressionBody is not null)
            return Until(property, expressionBody.GetFirstToken()) + " { get; }";
        if (property.AccessorList is not { } accessors)
            return Until(property, null);

        var summary = accessors.Accessors.Select(a =>
            string.Concat(a.Modifiers.Select(m => m.Text + " ")) + a.Keyword.Text + ";");
        return $"{Until(property, accessors.OpenBraceToken)} {{ {string.Join(" ", summary)} }}";
    }

    // Field initializers are dropped (often large), but const values are kept: they are
    // usually what a reader is looking for.
    static string VariableText(VariableDeclaratorSyntax variable)
    {
        if (variable.Parent?.Parent is not BaseFieldDeclarationSyntax field)
            return Until(variable, null);
        var prefix = Until(field, field.Declaration.Variables[0].GetFirstToken());
        var isConst = field.Modifiers.Any(SyntaxKind.ConstKeyword);
        var declarator = isConst ? Until(variable, null) : variable.Identifier.Text;
        return $"{prefix} {declarator}";
    }

    static SyntaxToken? FirstToken(SyntaxNode? node) => node?.GetFirstToken();

    static SyntaxToken? Semicolon(BaseTypeDeclarationSyntax type) => type switch
    {
        TypeDeclarationSyntax t when !t.SemicolonToken.IsMissing => t.SemicolonToken,
        _ => null,
    };

    /// <summary>Joins tokens up to <paramref name="stop"/>, collapsing any trivia (whitespace, comments) to one space.</summary>
    static string Until(SyntaxNode node, SyntaxToken? stop)
    {
        var sb = new StringBuilder();
        SyntaxToken previous = default;
        foreach (var token in node.DescendantTokens())
        {
            if (stop is { } s && token == s)
                break;
            if (token.IsMissing)
                continue;
            if (sb.Length > 0 && (previous.HasTrailingTrivia || token.HasLeadingTrivia)
                && !token.IsKind(SyntaxKind.CommaToken) && !token.IsKind(SyntaxKind.CloseParenToken)
                && !token.IsKind(SyntaxKind.CloseBracketToken) && !token.IsKind(SyntaxKind.DotToken)
                && !previous.IsKind(SyntaxKind.OpenParenToken) && !previous.IsKind(SyntaxKind.OpenBracketToken))
                sb.Append(' ');
            sb.Append(token.Text);
            previous = token;
        }
        return sb.ToString();
    }
}
