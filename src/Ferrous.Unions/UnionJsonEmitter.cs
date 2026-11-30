using System.Text;

namespace Ferrous.Unions;

internal static class UnionJsonEmitter
{
    public static void EmitJsonConverter(StringBuilder sb, UnionModel model, bool isRecord)
    {
        sb.AppendLine();
        sb.Append("    /// <summary>NativeAOT-safe discriminator-tagged JSON converter for <see cref=\"").Append(model.Name).AppendLine("\"/>.</summary>");
        sb.Append("    public sealed class ").Append(model.Name).Append("JsonConverter : global::System.Text.Json.Serialization.JsonConverter<").Append(model.Name).AppendLine(">");
        sb.AppendLine("    {");
        EmitReadMethod(sb, model);
        sb.AppendLine();
        EmitWriteMethod(sb, model, isRecord);
        sb.AppendLine("    }");
    }

    private static void EmitReadMethod(StringBuilder sb, UnionModel model)
    {
        sb.Append("        public override ").Append(model.Name).AppendLine(" Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("        {");
        sb.AppendLine("            using var doc = global::System.Text.Json.JsonDocument.ParseValue(ref reader);");
        sb.AppendLine("            var root = doc.RootElement;");
        sb.AppendLine("            if (!root.TryGetProperty(\"$type\", out var typeProp) || typeProp.ValueKind != global::System.Text.Json.JsonValueKind.String)");
        sb.AppendLine("            {");
        sb.AppendLine("                throw new global::System.Text.Json.JsonException(\"Missing '$type' discriminator property.\");");
        sb.AppendLine("            }");
        sb.AppendLine("            switch (typeProp.GetString())");
        sb.AppendLine("            {");
        foreach (VariantModel variant in model.Variants)
        {
            EmitReadVariantCase(sb, model, variant);
        }

        sb.AppendLine("                default:");
        sb.AppendLine("                    throw new global::System.Text.Json.JsonException($\"Unknown union variant '{typeProp.GetString()}'.\");");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
    }

    private static void EmitReadVariantCase(StringBuilder sb, UnionModel model, VariantModel variant)
    {
        sb.Append("                case \"").Append(variant.Name).AppendLine("\":");
        sb.AppendLine("                {");
        for (int p = 0; p < variant.Parameters.Length; p++)
        {
            ParameterModel param = variant.Parameters[p];
            sb.Append("                    var p").Append(p).Append("Info = (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(param.TypeName).Append(">)options.GetTypeInfo(typeof(").Append(param.TypeName).AppendLine("));");
            sb.Append("                    var p").Append(p).Append(" = root.TryGetProperty(\"").Append(param.Name).Append("\", out var el").Append(p).Append(") ? global::System.Text.Json.JsonSerializer.Deserialize(el").Append(p).Append(".GetRawText(), p").Append(p).AppendLine("Info)! : default!;");
        }

        sb.Append("                    return ").Append(model.Name).Append('.').Append(variant.Name).Append('(');
        for (int p = 0; p < variant.Parameters.Length; p++)
        {
            if (p > 0)
            {
                sb.Append(", ");
            }

            sb.Append('p').Append(p);
        }

        sb.AppendLine(");");
        sb.AppendLine("                }");
    }

    private static void EmitWriteMethod(StringBuilder sb, UnionModel model, bool isRecord)
    {
        sb.Append("        public override void Write(global::System.Text.Json.Utf8JsonWriter writer, ").Append(model.Name).AppendLine(" value, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("        {");
        sb.AppendLine("            writer.WriteStartObject();");
        if (isRecord)
        {
            EmitWriteRecordCases(sb, model);
        }
        else
        {
            EmitWriteStructCases(sb, model);
        }

        sb.AppendLine("            writer.WriteEndObject();");
        sb.AppendLine("        }");
    }

    private static void EmitWriteRecordCases(StringBuilder sb, UnionModel model)
    {
        sb.AppendLine("            switch (value)");
        sb.AppendLine("            {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("                case ").Append(variant.Name).AppendLine("Case c:");
            sb.Append("                    writer.WriteString(\"$type\", \"").Append(variant.Name).AppendLine("\");");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("                    writer.WritePropertyName(\"").Append(param.Name).AppendLine("\");");
                sb.Append("                    global::System.Text.Json.JsonSerializer.Serialize(writer, c.").Append(param.Name)
                    .Append(", (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(param.TypeName)
                    .Append(">)options.GetTypeInfo(typeof(").Append(param.TypeName).AppendLine(")));");
            }

            sb.AppendLine("                    break;");
        }

        sb.AppendLine("                default:");
        sb.AppendLine("                    throw new global::System.Text.Json.JsonException(\"Unknown union variant.\");");
        sb.AppendLine("            }");
    }

    private static void EmitWriteStructCases(StringBuilder sb, UnionModel model)
    {
        sb.AppendLine("            switch (value._tag)");
        sb.AppendLine("            {");
        foreach (VariantModel variant in model.Variants)
        {
            sb.Append("                case Kind.").Append(variant.Name).AppendLine(":");
            sb.Append("                    writer.WriteString(\"$type\", \"").Append(variant.Name).AppendLine("\");");
            foreach (ParameterModel param in variant.Parameters)
            {
                sb.Append("                    writer.WritePropertyName(\"").Append(param.Name).AppendLine("\");");
                sb.Append("                    global::System.Text.Json.JsonSerializer.Serialize(writer, value.").Append(UnionModel.FieldName(variant, param))
                    .Append("!, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(param.TypeName)
                    .Append(">)options.GetTypeInfo(typeof(").Append(param.TypeName).AppendLine(")));");
            }

            sb.AppendLine("                    break;");
        }

        sb.AppendLine("                default:");
        sb.AppendLine("                    throw CreateUninitializedException();");
        sb.AppendLine("            }");
    }
}
