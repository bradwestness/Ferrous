using System.Text.RegularExpressions;
using Ferrous.Tool.Commands;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Tool.Docs;

internal sealed class ApiDocModel
{
    public ApiDocModel(string title, List<ApiTypeDoc> types, string? typestateMermaid)
    {
        Title = title;
        Types = types;
        TypestateMermaid = typestateMermaid;
    }

    public string Title { get; }

    public List<ApiTypeDoc> Types { get; }

    public string? TypestateMermaid { get; }
}

internal sealed class ApiTypeDoc
{
    public ApiTypeDoc(
        string ns,
        string name,
        string kind,
        string summary,
        List<string> badges,
        string? newtypeUnderlying,
        List<ApiMemberDoc> variants,
        List<ApiMemberDoc> members)
    {
        Namespace = ns;
        Name = name;
        Kind = kind;
        Summary = summary;
        Badges = badges;
        NewtypeUnderlying = newtypeUnderlying;
        Variants = variants;
        Members = members;
    }

    public string Namespace { get; }

    public string Name { get; }

    public string Kind { get; }

    public string Summary { get; }

    public List<string> Badges { get; }

    public string? NewtypeUnderlying { get; }

    public List<ApiMemberDoc> Variants { get; }

    public List<ApiMemberDoc> Members { get; }

    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";

    public string FileName => FullName.Replace('<', '_').Replace('>', '_').Replace(',', '_').Replace(" ", string.Empty) + ".html";
}

internal sealed class ApiMemberDoc
{
    public ApiMemberDoc(string name, string signature, string kind, string summary, List<string> badges)
    {
        Name = name;
        Signature = signature;
        Kind = kind;
        Summary = summary;
        Badges = badges;
    }

    public string Name { get; }

    public string Signature { get; }

    public string Kind { get; }

    public string Summary { get; }

    public List<string> Badges { get; }
}

internal static partial class ApiDocExtractor
{
    private static readonly HashSet<string> BadgeAttributes =
    [
        "DiscriminatedUnion",
        "Newtype",
        "Typestate",
        "MustUse",
        "NoAlloc",
        "NoThrow",
        "Checked",
        "NoDefault",
        "Closed",
        "Immutable",
        "ThreadConfined",
        "Consuming",
        "ConsumesSelf",
    ];

    [GeneratedRegex(@"<summary>(.*?)</summary>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SummaryRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex XmlTagRegex();

    public static ApiDocModel Extract(string title, List<string> files, string rootPath)
    {
        var types = new List<ApiTypeDoc>();
        foreach (string file in files)
        {
            SyntaxTree tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
            CompilationUnitSyntax root = tree.GetCompilationUnitRoot();
            foreach (BaseTypeDeclarationSyntax typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                if (!typeDecl.Modifiers.Any(SyntaxKind.PublicKeyword))
                {
                    continue;
                }

                types.Add(ExtractType(typeDecl));
            }
        }

        types.Sort(static (a, b) => string.Compare(a.FullName, b.FullName, StringComparison.Ordinal));

        string? mermaid = null;
        Results.Result<string, string> graphResult = GraphCommand.Run([rootPath]);
        if (graphResult.TryGetOk(out string? graph) && !string.IsNullOrWhiteSpace(graph))
        {
            mermaid = graph;
        }

        return new ApiDocModel(title, types, mermaid);
    }

    private static ApiTypeDoc ExtractType(BaseTypeDeclarationSyntax typeDecl)
    {
        string ns = GetNamespace(typeDecl);
        string name = typeDecl switch
        {
            TypeDeclarationSyntax td when td.TypeParameterList is not null => td.Identifier.Text + td.TypeParameterList,
            _ => typeDecl.Identifier.Text,
        };
        string kind = typeDecl switch
        {
            RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
            StructDeclarationSyntax => "struct",
            InterfaceDeclarationSyntax => "interface",
            EnumDeclarationSyntax => "enum",
            _ => "class",
        };

        List<string> badges = ExtractBadges(typeDecl.AttributeLists);
        string? newtypeUnderlying = ExtractNewtypeUnderlying(typeDecl.AttributeLists);
        string summary = ExtractSummary(typeDecl);
        var variants = new List<ApiMemberDoc>();
        var members = new List<ApiMemberDoc>();

        if (typeDecl is EnumDeclarationSyntax enumDecl)
        {
            foreach (EnumMemberDeclarationSyntax member in enumDecl.Members)
            {
                members.Add(new ApiMemberDoc(
                    member.Identifier.Text,
                    member.ToString().Trim(),
                    "enum member",
                    ExtractSummary(member),
                    []));
            }
        }
        else if (typeDecl is TypeDeclarationSyntax td)
        {
            bool isUnion = badges.Contains("DiscriminatedUnion");
            ExtractTypeMembers(td, isUnion, variants, members);
        }

        return new ApiTypeDoc(ns, name, kind, summary, badges, newtypeUnderlying, variants, members);
    }

    private static void ExtractTypeMembers(
        TypeDeclarationSyntax td,
        bool isUnion,
        List<ApiMemberDoc> variants,
        List<ApiMemberDoc> members)
    {
        foreach (MemberDeclarationSyntax member in td.Members)
        {
            if (!member.Modifiers.Any(SyntaxKind.PublicKeyword) && td is not InterfaceDeclarationSyntax)
            {
                continue;
            }

            List<string> mBadges = ExtractBadges(member.AttributeLists);
            string summary = ExtractSummary(member);

            if (member is MethodDeclarationSyntax method)
            {
                string sig = $"{method.ReturnType} {method.Identifier}{method.TypeParameterList}{method.ParameterList}";
                var doc = new ApiMemberDoc(method.Identifier.Text, sig, "method", summary, mBadges);
                if (isUnion && method.Modifiers.Any(SyntaxKind.StaticKeyword) && method.Modifiers.Any(SyntaxKind.PartialKeyword))
                {
                    variants.Add(doc);
                }
                else
                {
                    members.Add(doc);
                }
            }
            else if (member is PropertyDeclarationSyntax prop)
            {
                string sig = $"{prop.Type} {prop.Identifier}";
                members.Add(new ApiMemberDoc(prop.Identifier.Text, sig, "property", summary, mBadges));
            }
            else if (member is ConstructorDeclarationSyntax ctor)
            {
                string sig = $"{ctor.Identifier}{ctor.ParameterList}";
                members.Add(new ApiMemberDoc(ctor.Identifier.Text, sig, "constructor", summary, mBadges));
            }
        }
    }

    private static List<string> ExtractBadges(SyntaxList<AttributeListSyntax> lists)
    {
        var badges = new List<string>();
        foreach (AttributeListSyntax list in lists)
        {
            foreach (AttributeSyntax attr in list.Attributes)
            {
                string raw = attr.Name.ToString();
                int dot = raw.LastIndexOf('.');
                string shortName = dot >= 0 ? raw[(dot + 1)..] : raw;
                if (shortName.EndsWith("Attribute", StringComparison.Ordinal))
                {
                    shortName = shortName[..^"Attribute".Length];
                }

                if (BadgeAttributes.Contains(shortName) && !badges.Contains(shortName))
                {
                    badges.Add(shortName);
                }
            }
        }

        return badges;
    }

    private static string? ExtractNewtypeUnderlying(SyntaxList<AttributeListSyntax> lists)
    {
        foreach (AttributeListSyntax list in lists)
        {
            foreach (AttributeSyntax attr in list.Attributes)
            {
                string raw = attr.Name.ToString();
                if ((raw.EndsWith("Newtype", StringComparison.Ordinal) || raw.EndsWith("NewtypeAttribute", StringComparison.Ordinal))
                    && attr.ArgumentList?.Arguments.Count > 0
                    && attr.ArgumentList.Arguments[0].Expression is TypeOfExpressionSyntax typeOfExpr)
                {
                    return typeOfExpr.Type.ToString();
                }
            }
        }

        return null;
    }

    private static string GetNamespace(SyntaxNode node)
    {
        for (SyntaxNode? cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is BaseNamespaceDeclarationSyntax nsDecl)
            {
                return nsDecl.Name.ToString();
            }
        }

        return string.Empty;
    }

    private static string ExtractSummary(SyntaxNode node)
    {
        string raw = string.Join("\n", node.GetLeadingTrivia()
            .Where(static t => t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
            .Select(static t => t.ToString().Replace("///", string.Empty, StringComparison.Ordinal).Trim()));

        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        Match match = SummaryRegex().Match(raw);
        string text = match.Success ? match.Groups[1].Value : raw;
        text = XmlTagRegex().Replace(text, string.Empty);
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
