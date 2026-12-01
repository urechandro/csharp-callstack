using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace CSharpCallgraph;

/// <summary>Flattens XML doc comments (summary, then remarks) to plain text.</summary>
public static partial class DocComments
{
    public static string For(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml))
            return "";

        XElement root;
        try
        {
            root = XElement.Parse(xml);
        }
        catch (XmlException)
        {
            return "";
        }

        var parts = new[] { "summary", "remarks" }
            .Select(name => root.Element(name))
            .Where(e => e is not null)
            .Select(e => Collapse(Flatten(e!)))
            .Where(s => s.Length > 0);
        return string.Join("\n", parts);
    }

    static string Flatten(XElement element)
    {
        var sb = new StringBuilder();
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText text:
                    sb.Append(text.Value);
                    break;
                case XElement { Name.LocalName: "see" or "seealso" } see:
                    sb.Append(CrefName(see) ?? see.Value);
                    break;
                case XElement { Name.LocalName: "paramref" or "typeparamref" } reference:
                    sb.Append((string?)reference.Attribute("name"));
                    break;
                case XElement { Name.LocalName: "para" or "br" } block:
                    sb.Append(' ').Append(Flatten(block)).Append(' ');
                    break;
                case XElement other:
                    sb.Append(Flatten(other));
                    break;
            }
        }
        return sb.ToString();
    }

    // "T:Ns.Type.Member(System.Int32)" -> "Member"; langword -> its keyword.
    static string? CrefName(XElement see)
    {
        if ((string?)see.Attribute("langword") is { } keyword)
            return keyword;
        if ((string?)see.Attribute("cref") is not { } cref)
            return null;
        var name = cref.Contains(':') ? cref[(cref.IndexOf(':') + 1)..] : cref;
        if (name.IndexOf('(') is var paren and >= 0)
            name = name[..paren];
        return name[(name.LastIndexOf('.') + 1)..];
    }

    static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
