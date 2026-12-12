using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Symbols;

/// <summary>Compact, stable text renderings of symbols.</summary>
public static partial class SymbolText
{
    private const SymbolDisplayMiscellaneousOptions Misc =
        SymbolDisplayMiscellaneousOptions.UseSpecialTypes
        | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
        | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
        | SymbolDisplayMiscellaneousOptions.UseErrorTypeSymbolName;

    private const SymbolDisplayParameterOptions Params =
        SymbolDisplayParameterOptions.IncludeType
        | SymbolDisplayParameterOptions.IncludeName
        | SymbolDisplayParameterOptions.IncludeDefaultValue
        | SymbolDisplayParameterOptions.IncludeParamsRefOut
        | SymbolDisplayParameterOptions.IncludeExtensionThis;

    /// <summary>Full declaration line: accessibility, modifiers, return type, name, parameters.</summary>
    private static readonly SymbolDisplayFormat DeclarationFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters
            | SymbolDisplayGenericsOptions.IncludeVariance
            | SymbolDisplayGenericsOptions.IncludeTypeConstraints,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeModifiers
            | SymbolDisplayMemberOptions.IncludeAccessibility
            | SymbolDisplayMemberOptions.IncludeRef
            | SymbolDisplayMemberOptions.IncludeExplicitInterface
            | SymbolDisplayMemberOptions.IncludeConstantValue,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword,
        parameterOptions: Params,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: Misc);

    /// <summary>Short "Type.Member" name used when listing where something is referenced.</summary>
    private static readonly SymbolDisplayFormat ShortFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        miscellaneousOptions: Misc);

    /// <summary>Type names as they appear in base lists etc.</summary>
    private static readonly SymbolDisplayFormat TypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: Misc);

    /// <summary>Declaration-style signature, e.g. <c>public Task&lt;Order&gt; PlaceAsync(OrderRequest request)</c>.</summary>
    public static string Declaration(ISymbol symbol)
    {
        var text = DefaultValueCast().Replace(symbol.ToDisplayString(DeclarationFormat), "default");
        if (symbol is INamedTypeSymbol type)
        {
            text = TypeModifiers(type) + text;
            var bases = BaseList(type);
            if (bases.Count > 0) text += " : " + string.Join(", ", bases);
        }

        return text;
    }

    /// <summary>Roslyn renders optional struct defaults as "default(CancellationToken)"; "default" is what people write.</summary>
    [GeneratedRegex(@"default\([^()]*\)")]
    private static partial Regex DefaultValueCast();

    /// <summary>Roslyn's display omits type modifiers; add accessibility and static/abstract/sealed.</summary>
    private static string TypeModifiers(INamedTypeSymbol type)
    {
        var sb = new StringBuilder();
        var access = type.DeclaredAccessibility switch
        {
            Accessibility.Public => "public ",
            Accessibility.Internal => "internal ",
            Accessibility.Private => "private ",
            Accessibility.Protected => "protected ",
            Accessibility.ProtectedOrInternal => "protected internal ",
            Accessibility.ProtectedAndInternal => "private protected ",
            _ => "",
        };
        sb.Append(access);
        if (type.TypeKind == TypeKind.Class)
        {
            if (type.IsStatic) sb.Append("static ");
            else if (type.IsAbstract) sb.Append("abstract ");
            else if (type.IsSealed) sb.Append("sealed ");
        }

        return sb.ToString();
    }

    /// <summary>"Type.Member" style name.</summary>
    public static string MemberName(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } ctor
            => ctor.ContainingType.ToDisplayString(ShortFormat) + ".ctor",
        IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove } accessor
            when accessor.AssociatedSymbol is not null => MemberName(accessor.AssociatedSymbol),
        _ => symbol.ToDisplayString(ShortFormat),
    };

    public static string TypeName(ITypeSymbol type) => type.ToDisplayString(TypeFormat);

    /// <summary>Explicit base type (unless object/ValueType/Enum) followed by directly declared interfaces.</summary>
    public static List<string> BaseList(INamedTypeSymbol type)
    {
        var list = new List<string>();
        if (type.BaseType is { } bt && type.TypeKind == TypeKind.Class
            && bt.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum))
        {
            list.Add(TypeName(bt));
        }

        // Records implement IEquatable<Self> implicitly; listing it is noise.
        list.AddRange(type.Interfaces.Where(i => !IsRecordEquatable(type, i)).Select(TypeName));
        return list;
    }

    public static bool IsRecordEquatable(INamedTypeSymbol type, INamedTypeSymbol iface)
        => type.IsRecord && iface.Name == "IEquatable" && iface.TypeArguments.Length == 1
            && SymbolEqualityComparer.Default.Equals(iface.TypeArguments[0], type);

    /// <summary>Roslyn documentation comment ID: a stable handle callers can pass back in, e.g. <c>M:Ns.Type.Method(System.String)</c>.</summary>
    public static string Id(ISymbol symbol)
    {
        var id = DocumentationCommentId.CreateDeclarationId(symbol.OriginalDefinition) ?? symbol.ToDisplayString();
        // Roslyn appends "~ReturnType" to method ids; it's only needed to tell conversion operators apart.
        var tilde = id.IndexOf('~', StringComparison.Ordinal);
        return tilde > 0 && symbol is not IMethodSymbol { MethodKind: MethodKind.Conversion } ? id[..tilde] : id;
    }

    /// <summary>One-word kind label.</summary>
    public static string Kind(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol { IsRecord: true, TypeKind: TypeKind.Struct } => "record struct",
        INamedTypeSymbol { IsRecord: true } => "record",
        INamedTypeSymbol t => t.TypeKind switch
        {
            TypeKind.Class => "class",
            TypeKind.Interface => "interface",
            TypeKind.Struct => "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => t.TypeKind.ToString().ToLowerInvariant(),
        },
        IMethodSymbol m => m.MethodKind switch
        {
            MethodKind.Constructor or MethodKind.StaticConstructor => "ctor",
            MethodKind.UserDefinedOperator or MethodKind.Conversion => "operator",
            MethodKind.LocalFunction => "local function",
            _ => "method",
        },
        IPropertySymbol { IsIndexer: true } => "indexer",
        IPropertySymbol => "property",
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enum member",
        IFieldSymbol { IsConst: true } => "const",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        INamespaceSymbol => "namespace",
        _ => symbol.Kind.ToString().ToLowerInvariant(),
    };

    /// <summary>Plain-text summary from the XML doc comment, or null.</summary>
    public static string? Summary(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml(expandIncludes: false);
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var summary = XElement.Parse(xml).Element("summary");
            if (summary is null) return null;
            var sb = new StringBuilder();
            foreach (var node in summary.Nodes())
            {
                switch (node)
                {
                    case XText t:
                        sb.Append(t.Value);
                        break;
                    case XElement e when e.Attribute("cref") is { } cref:
                        sb.Append(CrefName(cref.Value));
                        break;
                    case XElement e when e.Attribute("langword") is { } lw:
                        sb.Append(lw.Value);
                        break;
                    case XElement e:
                        sb.Append(e.Value);
                        break;
                }
            }

            var text = string.Join(' ', sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length == 0 ? null : text;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string CrefName(string cref)
    {
        var name = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        if (paren >= 0) name = name[..paren];
        var parts = name.Split('.');
        return parts.Length >= 2 && cref.StartsWith("T:", StringComparison.Ordinal) is false
            ? $"{parts[^2]}.{parts[^1]}"
            : parts[^1];
    }

    /// <summary>Attributes as written, e.g. <c>[Route("api/orders")]</c>; compiler-generated ones are skipped.</summary>
    public static IEnumerable<string> Attributes(ISymbol symbol)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass is null) continue;
            var name = attr.AttributeClass.Name;
            if (name.EndsWith("Attribute", StringComparison.Ordinal)) name = name[..^"Attribute".Length];
            if (name is "Nullable" or "NullableContext" or "CompilerGenerated" or "AsyncStateMachine"
                or "IsReadOnly" or "DebuggerStepThrough" or "IteratorStateMachine" or "Extension")
                continue;

            var args = attr.ConstructorArguments.Select(FormatConstant)
                .Concat(attr.NamedArguments.Select(a => $"{a.Key} = {FormatConstant(a.Value)}"))
                .ToArray();
            yield return args.Length == 0 ? $"[{name}]" : $"[{name}({string.Join(", ", args)})]";
        }
    }

    private static string FormatConstant(TypedConstant c) => c.Kind switch
    {
        TypedConstantKind.Array => "[" + string.Join(", ", c.Values.Select(FormatConstant)) + "]",
        TypedConstantKind.Type => $"typeof({(c.Value as ITypeSymbol)?.Name})",
        _ => c.Value switch
        {
            null => "null",
            string s => $"\"{s}\"",
            bool b => b ? "true" : "false",
            _ => Convert.ToString(c.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "null",
        },
    };
}
