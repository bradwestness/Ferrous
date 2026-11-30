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
        string declarationSignature,
        List<string> baseTypes,
        XmlDocInfo xmlDoc,
        List<string> badges,
        string? newtypeUnderlying,
        List<ApiMemberDoc> variants,
        List<ApiMemberDoc> members)
    {
        Namespace = ns;
        Name = name;
        Kind = kind;
        DeclarationSignature = declarationSignature;
        BaseTypes = baseTypes;
        XmlDoc = xmlDoc;
        Badges = badges;
        NewtypeUnderlying = newtypeUnderlying;
        Variants = variants;
        Members = members;
    }

    public string Namespace { get; }

    public string Name { get; }

    public string Kind { get; }

    public string DeclarationSignature { get; }

    public List<string> BaseTypes { get; }

    public XmlDocInfo XmlDoc { get; }

    public string Summary => XmlDoc.SummaryPlain;

    public List<string> Badges { get; }

    public string? NewtypeUnderlying { get; }

    public List<ApiMemberDoc> Variants { get; }

    public List<ApiMemberDoc> Members { get; }

    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";

    public string FileName => FullName.Replace('<', '_').Replace('>', '_').Replace(',', '_').Replace(" ", string.Empty) + ".html";
}

internal sealed class ApiMemberDoc
{
    public ApiMemberDoc(string name, string signature, string kind, XmlDocInfo xmlDoc, List<string> badges)
    {
        Name = name;
        Signature = signature;
        Kind = kind;
        XmlDoc = xmlDoc;
        Badges = badges;
    }

    public string Name { get; }

    public string Signature { get; }

    public string Kind { get; }

    public XmlDocInfo XmlDoc { get; }

    public string Summary => XmlDoc.SummaryPlain;

    public List<string> Badges { get; }
}

internal static class ApiDocExtractor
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
        ResolveInheritDocs(types);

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

        string declSig = BuildTypeSignature(typeDecl, kind, name);
        List<string> baseTypes = typeDecl.BaseList is not null
            ? [.. typeDecl.BaseList.Types.Select(static bt => bt.Type.ToString().Trim())]
            : [];
        List<string> badges = ExtractBadges(typeDecl.AttributeLists);
        string? newtypeUnderlying = ExtractNewtypeUnderlying(typeDecl.AttributeLists);
        XmlDocInfo xmlDoc = XmlDocParser.Parse(typeDecl);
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
                    XmlDocParser.Parse(member),
                    []));
            }
        }
        else if (typeDecl is TypeDeclarationSyntax td)
        {
            bool isUnion = badges.Contains("DiscriminatedUnion");
            ExtractTypeMembers(td, isUnion, variants, members);
        }

        return new ApiTypeDoc(ns, name, kind, declSig, baseTypes, xmlDoc, badges, newtypeUnderlying, variants, members);
    }

    private static void ResolveInheritDocs(List<ApiTypeDoc> types)
    {
        var byShortName = new Dictionary<string, ApiTypeDoc>(StringComparer.Ordinal);
        foreach (ApiTypeDoc t in types)
        {
            byShortName[StripGenericArgs(t.Name)] = t;
            byShortName[StripGenericArgs(t.FullName)] = t;
        }

        foreach (ApiTypeDoc type in types)
        {
            if (type.BaseTypes.Count == 0)
            {
                continue;
            }

            for (int i = 0; i < type.Members.Count; i++)
            {
                ApiMemberDoc member = type.Members[i];
                if (!member.XmlDoc.HasInheritDoc || !string.IsNullOrWhiteSpace(member.XmlDoc.SummaryPlain))
                {
                    continue;
                }

                XmlDocInfo? inherited = FindInheritedDoc(type.BaseTypes, member.Name, byShortName);
                if (inherited is not null)
                {
                    type.Members[i] = new ApiMemberDoc(member.Name, member.Signature, member.Kind, inherited, member.Badges);
                }
            }
        }
    }

    private static XmlDocInfo? FindInheritedDoc(
        List<string> baseTypes,
        string memberName,
        Dictionary<string, ApiTypeDoc> lookup)
    {
        foreach (string baseRef in baseTypes)
        {
            string key = StripGenericArgs(baseRef);
            if (!lookup.TryGetValue(key, out ApiTypeDoc? baseDoc))
            {
                continue;
            }

            foreach (ApiMemberDoc bm in baseDoc.Members)
            {
                if (bm.Name == memberName && !string.IsNullOrWhiteSpace(bm.XmlDoc.SummaryPlain))
                {
                    return bm.XmlDoc;
                }
            }
        }

        return null;
    }

    private static string StripGenericArgs(string name)
    {
        int idx = name.IndexOf('<');
        return idx >= 0 ? name[..idx] : name;
    }

    private static string BuildTypeSignature(BaseTypeDeclarationSyntax typeDecl, string kind, string name)
    {
        string modifiers = typeDecl.Modifiers.ToString().Trim();
        string baseList = typeDecl.BaseList is not null ? " " + typeDecl.BaseList.ToString().Trim() : string.Empty;
        string constraints = typeDecl is TypeDeclarationSyntax td && td.ConstraintClauses.Count > 0
            ? " " + string.Join(" ", td.ConstraintClauses.Select(static c => c.ToString().Trim()))
            : string.Empty;
        return $"{modifiers} {kind} {name}{baseList}{constraints}".Trim();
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
            XmlDocInfo xmlDoc = XmlDocParser.Parse(member);

            if (member is MethodDeclarationSyntax method)
            {
                string mods = method.Modifiers.ToString().Trim();
                string constraints = method.ConstraintClauses.Count > 0
                    ? " " + string.Join(" ", method.ConstraintClauses.Select(static c => c.ToString().Trim()))
                    : string.Empty;
                string sig = $"{mods} {method.ReturnType} {method.Identifier}{method.TypeParameterList}{method.ParameterList}{constraints}".Trim();
                var doc = new ApiMemberDoc(method.Identifier.Text, sig, "method", xmlDoc, mBadges);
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
                string mods = prop.Modifiers.ToString().Trim();
                string sig = $"{mods} {prop.Type} {prop.Identifier}".Trim();
                members.Add(new ApiMemberDoc(prop.Identifier.Text, sig, "property", xmlDoc, mBadges));
            }
            else if (member is ConstructorDeclarationSyntax ctor)
            {
                string mods = ctor.Modifiers.ToString().Trim();
                string sig = $"{mods} {ctor.Identifier}{ctor.ParameterList}".Trim();
                members.Add(new ApiMemberDoc(ctor.Identifier.Text, sig, "constructor", xmlDoc, mBadges));
            }
            else if (member is FieldDeclarationSyntax field)
            {
                string mods = field.Modifiers.ToString().Trim();
                foreach (VariableDeclaratorSyntax v in field.Declaration.Variables)
                {
                    string init = v.Initializer is not null ? $" = {v.Initializer.Value}" : string.Empty;
                    string sig = $"{mods} {field.Declaration.Type} {v.Identifier}{init}".Trim();
                    string fieldKind = field.Modifiers.Any(SyntaxKind.ConstKeyword) ? "constant" : "field";
                    members.Add(new ApiMemberDoc(v.Identifier.Text, sig, fieldKind, xmlDoc, mBadges));
                }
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
}
