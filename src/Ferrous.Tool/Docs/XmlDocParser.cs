using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ferrous.Tool.Docs;

internal sealed class XmlDocEntry
{
    public XmlDocEntry(string name, string descriptionHtml)
    {
        Name = name;
        DescriptionHtml = descriptionHtml;
    }

    public string Name { get; }

    public string DescriptionHtml { get; }
}

internal sealed class XmlDocInfo
{
    public static XmlDocInfo Empty { get; } = new(
        summaryHtml: string.Empty,
        summaryPlain: string.Empty,
        remarksHtml: string.Empty,
        returnsHtml: string.Empty,
        valueHtml: string.Empty,
        typeParams: [],
        parameters: [],
        exceptions: [],
        examples: []);

    public XmlDocInfo(
        string summaryHtml,
        string summaryPlain,
        string remarksHtml,
        string returnsHtml,
        string valueHtml,
        List<XmlDocEntry> typeParams,
        List<XmlDocEntry> parameters,
        List<XmlDocEntry> exceptions,
        List<string> examples,
        bool hasInheritDoc = false)
    {
        SummaryHtml = summaryHtml;
        SummaryPlain = summaryPlain;
        RemarksHtml = remarksHtml;
        ReturnsHtml = returnsHtml;
        ValueHtml = valueHtml;
        TypeParams = typeParams;
        Parameters = parameters;
        Exceptions = exceptions;
        Examples = examples;
        HasInheritDoc = hasInheritDoc;
    }

    public string SummaryHtml { get; }

    public string SummaryPlain { get; }

    public string RemarksHtml { get; }

    public string ReturnsHtml { get; }

    public string ValueHtml { get; }

    public List<XmlDocEntry> TypeParams { get; }

    public List<XmlDocEntry> Parameters { get; }

    public List<XmlDocEntry> Exceptions { get; }

    public List<string> Examples { get; }

    public bool HasInheritDoc { get; }
}

internal static class XmlDocParser
{
    public static XmlDocInfo Parse(SyntaxNode node)
    {
        string raw = ExtractRawXml(node);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return XmlDocInfo.Empty;
        }

        XElement? root = TryParseXmlRoot(raw);
        if (root is null)
        {
            string plain = NormalizeWhitespace(raw);
            return new XmlDocInfo(WebUtility.HtmlEncode(plain), plain, string.Empty, string.Empty, string.Empty, [], [], [], []);
        }

        XElement? summaryEl = root.Element("summary");
        string summaryHtml = summaryEl is not null ? RenderInlineHtml(summaryEl) : string.Empty;
        string summaryPlain = summaryEl is not null ? NormalizeWhitespace(summaryEl.Value) : string.Empty;

        string remarksHtml = root.Element("remarks") is XElement rem ? RenderInlineHtml(rem) : string.Empty;
        string returnsHtml = root.Element("returns") is XElement ret ? RenderInlineHtml(ret) : string.Empty;
        string valueHtml = root.Element("value") is XElement val ? RenderInlineHtml(val) : string.Empty;

        List<XmlDocEntry> typeParams = ParseNamedEntries(root, "typeparam", "name");
        List<XmlDocEntry> parameters = ParseNamedEntries(root, "param", "name");
        List<XmlDocEntry> exceptions = ParseExceptionEntries(root);
        List<string> examples = ParseExamples(root);
        bool hasInheritDoc = root.Element("inheritdoc") is not null;

        return new XmlDocInfo(summaryHtml, summaryPlain, remarksHtml, returnsHtml, valueHtml, typeParams, parameters, exceptions, examples, hasInheritDoc);
    }

    private static string ExtractRawXml(SyntaxNode node)
    {
        var sb = new StringBuilder();
        foreach (SyntaxTrivia trivia in node.GetLeadingTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
            {
                continue;
            }

            foreach (string rawLine in trivia.ToFullString().Split('\n'))
            {
                string trimmed = rawLine.TrimStart();
                if (trimmed.StartsWith("///", StringComparison.Ordinal))
                {
                    string body = trimmed.Length > 3 && trimmed[3] == ' ' ? trimmed[4..] : trimmed[3..];
                    sb.AppendLine(body.TrimEnd('\r'));
                }
                else if (trimmed.Length > 0)
                {
                    sb.AppendLine(trimmed.TrimEnd('\r'));
                }
            }
        }

        return sb.ToString().Trim();
    }

    private static XElement? TryParseXmlRoot(string raw)
    {
        try
        {
            return XElement.Parse($"<doc>{raw}</doc>", LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static List<XmlDocEntry> ParseNamedEntries(XElement root, string elementName, string attrName)
    {
        var list = new List<XmlDocEntry>();
        foreach (XElement el in root.Elements(elementName))
        {
            string name = el.Attribute(attrName)?.Value.Trim() ?? string.Empty;
            if (name.Length > 0)
            {
                list.Add(new XmlDocEntry(name, RenderInlineHtml(el)));
            }
        }

        return list;
    }

    private static List<XmlDocEntry> ParseExceptionEntries(XElement root)
    {
        var list = new List<XmlDocEntry>();
        foreach (XElement el in root.Elements("exception"))
        {
            string cref = CleanCref(el.Attribute("cref")?.Value ?? "Exception");
            list.Add(new XmlDocEntry(cref, RenderInlineHtml(el)));
        }

        return list;
    }

    private static List<string> ParseExamples(XElement root)
    {
        var list = new List<string>();
        foreach (XElement ex in root.Elements("example"))
        {
            XElement? codeEl = ex.Element("code");
            string text = (codeEl?.Value ?? ex.Value).Trim('\r', '\n');
            if (!string.IsNullOrWhiteSpace(text))
            {
                list.Add(DedentCode(text));
            }
        }

        return list;
    }

    private static string RenderInlineHtml(XElement element)
    {
        var sb = new StringBuilder();
        foreach (XNode node in element.Nodes())
        {
            if (node is XText text)
            {
                sb.Append(WebUtility.HtmlEncode(text.Value));
            }
            else if (node is XElement child)
            {
                AppendInlineElement(sb, child);
            }
        }

        return NormalizeHtmlWhitespace(sb.ToString());
    }

    private static void AppendInlineElement(StringBuilder sb, XElement child)
    {
        string name = child.Name.LocalName.ToLowerInvariant();
        switch (name)
        {
            case "c":
                sb.Append("<code>").Append(WebUtility.HtmlEncode(child.Value)).Append("</code>");
                break;
            case "paramref":
            case "typeparamref":
                sb.Append("<code>").Append(WebUtility.HtmlEncode(child.Attribute("name")?.Value ?? child.Value)).Append("</code>");
                break;
            case "see":
            case "seealso":
                string? cref = child.Attribute("cref")?.Value;
                string? langword = child.Attribute("langword")?.Value;
                string cleanedCref = cref is not null ? CleanCref(cref) : string.Empty;
                string label = !string.IsNullOrWhiteSpace(child.Value)
                    ? child.Value
                    : (langword ?? cleanedCref);
                if (cleanedCref.Length > 0 && langword is null)
                {
                    sb.Append("<code data-cref=\"").Append(WebUtility.HtmlEncode(cleanedCref)).Append("\">")
                        .Append(WebUtility.HtmlEncode(label)).Append("</code>");
                }
                else
                {
                    sb.Append("<code>").Append(WebUtility.HtmlEncode(label)).Append("</code>");
                }

                break;
            case "para":
                sb.Append("<br />").Append(RenderInlineHtml(child));
                break;
            default:
                sb.Append(RenderInlineHtml(child));
                break;
        }
    }

    private static string CleanCref(string cref)
    {
        string cleaned = cref.Trim();
        if (cleaned.Length > 2 && cleaned[1] == ':')
        {
            cleaned = cleaned[2..];
        }

        return cleaned.Replace('{', '<').Replace('}', '>');
    }

    private static string NormalizeWhitespace(string text)
    {
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string NormalizeHtmlWhitespace(string html)
    {
        var sb = new StringBuilder(html.Length);
        bool prevSpace = false;
        foreach (char ch in html.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    private static string DedentCode(string code)
    {
        string[] lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int minIndent = int.MaxValue;
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int indent = 0;
            while (indent < line.Length && line[indent] == ' ')
            {
                indent++;
            }

            if (indent < minIndent)
            {
                minIndent = indent;
            }
        }

        if (minIndent is 0 or int.MaxValue)
        {
            return string.Join('\n', lines);
        }

        return string.Join('\n', lines.Select(l => l.Length >= minIndent ? l[minIndent..] : l.TrimStart()));
    }
}
