using System.Text;

namespace Ferrous.Unions;

/// <summary>
/// Emits equality, hashing, formatting (<c>ToString</c>/<c>FormatError</c>), operators,
/// and implicit conversions for struct <c>[DiscriminatedUnion]</c> types.
/// </summary>
internal static class StructUnionValueSemanticsEmitter
{
    public static void EmitEqualityAndHashCode(StringBuilder sb, UnionModel model, string fullTypeName)
    {
        sb.AppendLine("    /// <inheritdoc />");
        sb.Append("    public bool Equals(").Append(fullTypeName).AppendLine(" other)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (_tag != other._tag)");
        sb.AppendLine("        {");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        return _tag switch");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            EmitEqualsVariantArm(sb, variant);
        }

        sb.AppendLine("            _ => true,");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.AppendLine("    /// <inheritdoc />");
        sb.Append("    public override bool Equals(object? obj) => obj is ").Append(fullTypeName).AppendLine(" other && Equals(other);");
        sb.AppendLine();

        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public override int GetHashCode()");
        sb.AppendLine("    {");
        sb.AppendLine("        var hash = new global::System.HashCode();");
        sb.AppendLine("        hash.Add(_tag);");
        sb.AppendLine("        switch (_tag)");
        sb.AppendLine("        {");
        foreach (VariantModel variant in model.Variants)
        {
            if (variant.Parameters.Length == 0)
            {
                continue;
            }

            sb.Append("            case Kind.").Append(variant.Name).AppendLine(":");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("                hash.Add(").Append(UnionModel.FieldName(variant, param)).AppendLine(");");
            }

            sb.AppendLine("                break;");
        }

        sb.AppendLine("        }");
        sb.AppendLine("        return hash.ToHashCode();");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    public static void EmitToStringAndOperators(StringBuilder sb, UnionModel model, string fullTypeName)
    {
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public override string ToString() => _tag switch");
        sb.AppendLine("    {");
        foreach (VariantModel variant in model.Variants)
        {
            EmitToStringVariantArm(sb, variant);
        }

        sb.AppendLine("        _ => \"Uninitialized\",");
        sb.AppendLine("    };");
        sb.AppendLine();

        sb.Append("    /// <summary>Determines whether two <see cref=\"").Append(model.Name).AppendLine("\"/> values are equal.</summary>");
        sb.Append("    public static bool operator ==(").Append(fullTypeName).Append(" left, ").Append(fullTypeName).AppendLine(" right) => left.Equals(right);");
        sb.AppendLine();
        sb.Append("    /// <summary>Determines whether two <see cref=\"").Append(model.Name).AppendLine("\"/> values are not equal.</summary>");
        sb.Append("    public static bool operator !=(").Append(fullTypeName).Append(" left, ").Append(fullTypeName).AppendLine(" right) => !left.Equals(right);");
        sb.AppendLine();
    }

    public static void EmitImplicitConversions(StringBuilder sb, UnionModel model, string fullTypeName)
    {
        if (!string.IsNullOrEmpty(model.TypeParameters))
        {
            return;
        }

        var singlePayloadCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (VariantModel v in model.Variants)
        {
            if (v.CanEmitImplicitFrom && v.Parameters.Length == 1)
            {
                string pt = v.Parameters[0].TypeName;
                singlePayloadCounts[pt] = singlePayloadCounts.TryGetValue(pt, out int c) ? c + 1 : 1;
            }
        }

        foreach (VariantModel v in model.Variants)
        {
            if (v.CanEmitImplicitFrom && v.Parameters.Length == 1
                && singlePayloadCounts.TryGetValue(v.Parameters[0].TypeName, out int count) && count == 1)
            {
                sb.Append("    /// <summary>Implicitly converts a <see cref=\"").Append(v.Parameters[0].TypeName)
                    .Append("\"/> into <see cref=\"").Append(model.Name).Append('.').Append(v.Name).AppendLine("\"/>.</summary>");
                sb.Append("    public static implicit operator ").Append(fullTypeName).Append('(')
                    .Append(v.Parameters[0].TypeName).Append(" value) => ").Append(v.Name).AppendLine("(value);");
                sb.AppendLine();
            }
        }
    }

    public static void EmitFormatError(StringBuilder sb, UnionModel model)
    {
        if (!model.Variants.Any(static v => v.ErrorMessage is not null))
        {
            return;
        }

        sb.AppendLine("    /// <summary>Formats this union using the variant's <c>[ErrorMessage]</c> template.</summary>");
        sb.AppendLine("    public string FormatError() => _tag switch");
        sb.AppendLine("    {");
        foreach (VariantModel v in model.Variants)
        {
            if (v.ErrorMessage is not null)
            {
                string expr = BuildErrorFormatExpression(v);
                sb.Append("        Kind.").Append(v.Name).Append(" => ").Append(expr).AppendLine(",");
            }
            else
            {
                sb.Append("        Kind.").Append(v.Name).Append(" => \"").Append(v.Name).AppendLine("\",");
            }
        }

        sb.AppendLine("        _ => throw CreateUninitializedException(),");
        sb.AppendLine("    };");
        sb.AppendLine();
    }

    private static void EmitEqualsVariantArm(StringBuilder sb, VariantModel variant)
    {
        sb.Append("            Kind.").Append(variant.Name).Append(" => ");
        if (variant.Parameters.Length == 0)
        {
            sb.AppendLine("true,");
            return;
        }

        for (int p = 0; p < variant.Parameters.Length; p++)
        {
            if (p > 0)
            {
                sb.Append(" && ");
            }

            ParameterModel param = variant.Parameters[p];
            string field = UnionModel.FieldName(variant, param);
            sb.Append("global::System.Collections.Generic.EqualityComparer<").Append(param.TypeName)
                .Append(">.Default.Equals(").Append(field).Append(", other.").Append(field).Append(')');
        }

        sb.AppendLine(",");
    }

    private static void EmitToStringVariantArm(StringBuilder sb, VariantModel variant)
    {
        if (variant.Parameters.Length == 0)
        {
            sb.Append("        Kind.").Append(variant.Name).Append(" => \"").Append(variant.Name).AppendLine("\",");
            return;
        }

        sb.Append("        Kind.").Append(variant.Name).Append(" => $\"").Append(variant.Name).Append('(');
        for (int p = 0; p < variant.Parameters.Length; p++)
        {
            if (p > 0)
            {
                sb.Append(", ");
            }

            sb.Append('{').Append(UnionModel.FieldName(variant, variant.Parameters[p])).Append('}');
        }

        sb.AppendLine(")\",");
    }

    private static string BuildErrorFormatExpression(VariantModel variant)
    {
        string template = variant.ErrorMessage ?? variant.Name;
        string escaped = template.Replace("\\", "\\\\").Replace("\"", "\\\"");
        foreach (ParameterModel param in variant.Parameters)
        {
            escaped = escaped.Replace("{" + param.Name + "}", "{" + UnionModel.FieldName(variant, param) + "}");
        }

        return "$\"" + escaped + "\"";
    }
}
