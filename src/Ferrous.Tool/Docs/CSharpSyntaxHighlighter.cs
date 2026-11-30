using System.Net;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ferrous.Tool.Docs;

internal static class CSharpSyntaxHighlighter
{
    public static string Highlight(string code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(code.Length * 2);
        foreach (SyntaxToken token in SyntaxFactory.ParseTokens(code))
        {
            AppendTrivia(sb, token.LeadingTrivia);
            AppendToken(sb, token);
            AppendTrivia(sb, token.TrailingTrivia);
        }

        return sb.ToString();
    }

    private static void AppendTrivia(StringBuilder sb, SyntaxTriviaList triviaList)
    {
        foreach (SyntaxTrivia trivia in triviaList)
        {
            string text = trivia.ToFullString();
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
                || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
            {
                sb.Append("<span class=\"tok-cmt\">").Append(WebUtility.HtmlEncode(text)).Append("</span>");
            }
            else
            {
                sb.Append(WebUtility.HtmlEncode(text));
            }
        }
    }

    private static void AppendToken(StringBuilder sb, SyntaxToken token)
    {
        if (token.IsKind(SyntaxKind.EndOfFileToken))
        {
            return;
        }

        string encoded = WebUtility.HtmlEncode(token.Text);
        string? cssClass = ClassifyToken(token);
        if (cssClass is null)
        {
            sb.Append(encoded);
        }
        else
        {
            sb.Append("<span class=\"").Append(cssClass).Append("\">").Append(encoded).Append("</span>");
        }
    }

    private static string? ClassifyToken(SyntaxToken token)
    {
        SyntaxKind kind = token.Kind();
        if (SyntaxFacts.IsKeywordKind(kind) || SyntaxFacts.IsContextualKeyword(kind))
        {
            return "tok-kw";
        }

        if (kind is SyntaxKind.StringLiteralToken
            or SyntaxKind.CharacterLiteralToken
            or SyntaxKind.InterpolatedStringTextToken
            or SyntaxKind.Utf8StringLiteralToken
            or SyntaxKind.SingleLineRawStringLiteralToken
            or SyntaxKind.MultiLineRawStringLiteralToken)
        {
            return "tok-str";
        }

        if (kind == SyntaxKind.NumericLiteralToken)
        {
            return "tok-num";
        }

        if (kind == SyntaxKind.IdentifierToken)
        {
            string text = token.ValueText;
            if (text.Length > 0 && char.IsUpper(text[0]))
            {
                return "tok-type";
            }

            return null;
        }

        return SyntaxFacts.IsPunctuation(kind) ? "tok-punc" : null;
    }
}
