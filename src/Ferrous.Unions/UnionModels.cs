using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Ferrous.Unions;

internal readonly struct UnionParseResult
{
    public UnionParseResult(UnionModel? model, Diagnostic? diagnostic)
    {
        Model = model;
        Diagnostic = diagnostic;
    }

    public UnionModel? Model { get; }

    public Diagnostic? Diagnostic { get; }
}

internal sealed class UnionModel
{
    public UnionModel(
        string? ns,
        string accessibility,
        bool isReadOnly,
        bool isRecordClass,
        string name,
        string typeParameters,
        string hintName,
        bool emitNativeProtocol,
        bool generateJsonConverter,
        ImmutableArray<VariantModel> variants)
    {
        Namespace = ns;
        Accessibility = accessibility;
        IsReadOnly = isReadOnly;
        IsRecordClass = isRecordClass;
        Name = name;
        TypeParameters = typeParameters;
        HintName = hintName;
        EmitNativeProtocol = emitNativeProtocol;
        GenerateJsonConverter = generateJsonConverter;
        Variants = variants;
    }

    public string? Namespace { get; }

    public string Accessibility { get; }

    public bool IsReadOnly { get; }

    public bool IsRecordClass { get; }

    public string Name { get; }

    public string TypeParameters { get; }

    public string HintName { get; }

    public bool EmitNativeProtocol { get; }

    public bool GenerateJsonConverter { get; }

    public ImmutableArray<VariantModel> Variants { get; }

    public static string FieldName(VariantModel variant, ParameterModel param) => $"_{variant.Name}_{param.Name}";
}

internal sealed class VariantModel
{
    public VariantModel(
        string name,
        string accessibility,
        ImmutableArray<ParameterModel> parameters,
        string? errorMessage = null,
        bool canEmitImplicitFrom = false)
    {
        Name = name;
        Accessibility = accessibility;
        Parameters = parameters;
        ErrorMessage = errorMessage;
        CanEmitImplicitFrom = canEmitImplicitFrom;
    }

    public string Name { get; }

    public string Accessibility { get; }

    public ImmutableArray<ParameterModel> Parameters { get; }

    public string? ErrorMessage { get; }

    public bool CanEmitImplicitFrom { get; }
}

internal sealed class ParameterModel
{
    public ParameterModel(string name, string typeName, bool isNullable)
    {
        Name = name;
        TypeName = typeName;
        IsNullable = isNullable;
    }

    public string Name { get; }

    public string TypeName { get; }

    public bool IsNullable { get; }
}
