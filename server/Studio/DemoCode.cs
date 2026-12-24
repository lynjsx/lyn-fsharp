using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace LynServer.Studio;

/// <summary>
/// What a component from the online registry may use when its demo runs on this computer. .NET has no permissions to take
/// away from code, so the compiled assembly is read before any of it is loaded: every type and member that it refers to
/// must be in this list (what computing and rendering a page needs), else it doesn't run. Not in it: files, network,
/// programs, environment, reflection, native code, threads, and Lyn's own database, mail, queue, storage and HTTP.
/// </summary>
internal static class DemoCode
{
    /// <summary>Whole namespaces, exactly as named: not the ones below them.</summary>
    private static readonly HashSet<string> Namespaces = new(StringComparer.Ordinal)
    {
        "System.Collections", "System.Collections.Generic", "System.Collections.ObjectModel", "System.Linq", "System.Text", "System.Text.RegularExpressions",
        "System.Globalization"
    };

    /// <summary>Types with all their members.</summary>
    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
    {
        // Values
        "System.Boolean", "System.Byte", "System.SByte", "System.Char", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64",
        "System.UInt64", "System.Int128", "System.UInt128", "System.Half", "System.Single", "System.Double", "System.Decimal", "System.String", "System.Guid",
        "System.DateTime", "System.DateTimeKind", "System.DateTimeOffset", "System.DateOnly", "System.TimeOnly", "System.TimeSpan", "System.DayOfWeek",
        "System.Object", "System.ValueType", "System.Enum", "System.Array", "System.Void", "System.Nullable", "System.Nullable`1", "System.Index", "System.Range",
        "System.Uri", "System.UriKind", "System.UriComponents", "System.UriFormat", "System.UriPartial", "System.Version",
        // Computing
        "System.Math", "System.MathF", "System.MidpointRounding", "System.Convert", "System.Base64FormattingOptions", "System.BitConverter", "System.Random",
        "System.HashCode", "System.StringComparer", "System.StringComparison", "System.StringSplitOptions", "System.StringNormalizationExtensions",
        "System.Span`1", "System.ReadOnlySpan`1", "System.MemoryExtensions", "System.Memory`1", "System.ReadOnlyMemory`1", "System.Lazy`1",
        // Interfaces
        "System.IDisposable", "System.IAsyncDisposable", "System.IComparable", "System.IComparable`1", "System.IEquatable`1", "System.IFormattable",
        "System.ISpanFormattable", "System.IFormatProvider", "System.ICustomFormatter", "System.ICloneable", "System.IConvertible", "System.TypeCode",
        "System.IParsable`1", "System.ISpanParsable`1",
        // Functions
        "System.Action", "System.Comparison`1", "System.Predicate`1", "System.Converter`2", "System.MulticastDelegate", "System.EventArgs",
        "System.EventHandler", "System.EventHandler`1", "System.AsyncCallback", "System.IAsyncResult",
        // Errors
        "System.Exception", "System.SystemException", "System.ApplicationException", "System.ArgumentException", "System.ArgumentNullException",
        "System.ArgumentOutOfRangeException", "System.InvalidOperationException", "System.InvalidCastException", "System.NotSupportedException",
        "System.NotImplementedException", "System.FormatException", "System.OverflowException", "System.DivideByZeroException", "System.ArithmeticException",
        "System.IndexOutOfRangeException", "System.NullReferenceException", "System.TimeoutException", "System.ObjectDisposedException",
        "System.OperationCanceledException", "System.AggregateException", "System.UriFormatException", "System.MissingMethodException", "System.RankException",
        // Attributes and what the C# compiler writes itself
        "System.Attribute", "System.AttributeUsageAttribute", "System.AttributeTargets", "System.FlagsAttribute", "System.ObsoleteAttribute",
        "System.ParamArrayAttribute", "System.RuntimeTypeHandle", "System.RuntimeFieldHandle", "System.Reflection.DefaultMemberAttribute",
        "System.Diagnostics.DebuggableAttribute", "System.Diagnostics.DebuggerBrowsableAttribute", "System.Diagnostics.DebuggerBrowsableState",
        "System.Diagnostics.DebuggerHiddenAttribute", "System.Diagnostics.DebuggerNonUserCodeAttribute", "System.Diagnostics.DebuggerStepThroughAttribute",
        "System.Diagnostics.DebuggerDisplayAttribute",
        "System.Runtime.CompilerServices.CompilationRelaxationsAttribute", "System.Runtime.CompilerServices.RuntimeCompatibilityAttribute",
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute", "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Runtime.CompilerServices.NullableAttribute", "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute", "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute", "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.ScopedRefAttribute", "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute", "System.Runtime.CompilerServices.IsExternalInit",
        "System.Runtime.CompilerServices.RequiredMemberAttribute", "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute",
        "System.Runtime.CompilerServices.PreserveBaseOverridesAttribute", "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute",
        "System.Runtime.CompilerServices.SwitchExpressionException", "System.Runtime.CompilerServices.ITuple", "System.Runtime.CompilerServices.StrongBox`1",
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute", "System.Runtime.CompilerServices.IAsyncStateMachine",
        "System.Runtime.CompilerServices.AsyncTaskMethodBuilder", "System.Runtime.CompilerServices.AsyncTaskMethodBuilder`1",
        "System.Runtime.CompilerServices.TaskAwaiter", "System.Runtime.CompilerServices.TaskAwaiter`1",
        "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
        // Lyn's own: what the code generated from .lynfs calls
        "LynServer.Runtime.LynNode", "LynServer.Runtime.Page", "LynServer.Runtime.ZIndex", "LynServer.Runtime.ContextStore", "LynServer.Runtime.MarkupPlace"
    };

    /// <summary>Types with only these members.</summary>
    private static readonly Dictionary<string, HashSet<string>> Members = new(StringComparer.Ordinal)
    {
        ["System.Type"] = new() { "GetTypeFromHandle", "op_Equality", "op_Inequality", "get_Name", "get_FullName" },
        ["LynServer.Runtime.ComponentContext"] = new() { "get_Current", "NextIslandId", "RegisterIsland", "get_ContextStore", "get_UsedComponents" },
        ["LynServer.Runtime.LiveHub"] = new() { "CaptureTrackedChannels" },
        ["System.Delegate"] = new() { "Combine", "Remove", "op_Equality", "op_Inequality" },
        ["System.Environment"] = new() { "get_NewLine" },
        ["System.Threading.Tasks.Task"] = new() { "get_CompletedTask", "FromResult", "GetAwaiter", "get_Result", "get_IsCompleted" },
        ["System.Threading.Tasks.Task`1"] = new() { "GetAwaiter", "get_Result", "get_IsCompleted" },
        ["System.Threading.Interlocked"] = new() { "CompareExchange" }, // what the compiler makes of `event`
        ["System.Runtime.CompilerServices.RuntimeHelpers"] = new() { "InitializeArray", "GetSubArray", "CreateSpan", "EnsureSufficientExecutionStack" },
        ["System.Runtime.InteropServices.CollectionsMarshal"] = new() { "SetCount", "AsSpan" } // what it makes of `[1, 2]` for a List
    };

    /// <summary>
    /// What the compiler puts into its own class, &lt;PrivateImplementationDetails&gt;, for spans of a few values (string.Concat of
    /// five). They can reach any memory, so the demo's own methods may not use them; its source can't name that class.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> CompilersOwn = new(StringComparer.Ordinal)
    {
        ["System.Runtime.CompilerServices.Unsafe"] = new() { "As", "Add", "AsRef" },
        ["System.Runtime.InteropServices.MemoryMarshal"] = new() { "CreateSpan", "CreateReadOnlySpan" }
    };
    private const string CompilersClass = "<PrivateImplementationDetails>";

    /// <summary>The helpers every .lynfs file has, without the ones for settings, database, queue and events; and those the generated code calls (_...).</summary>
    private static readonly HashSet<string> Helpers = new(StringComparer.Ordinal)
    {
        ".ctor", "SanitizeUrl", "SanitizeSrcset", "_dict", "_esc", "_attrEsc", "_decide", "_seen", "_renderChild", "_renderAttr", "_areaText", "_options", "_at", "_was", "_prop", "_contextGet", "_liveSpec",
        "_liveSpecMany", "dict", "mapOf", "stringMap", "list", "listOf", "rawHtml", "renderComponent", "encodeURIComponent", "truthy", "str", "num", "toInt",
        "toDouble", "ceilDiv", "eq", "ne", "get", "size", "len", "isEmpty", "upper", "lower", "trim", "contains", "startsWith", "endsWith", "replace", "substring",
        "join", "split", "map", "filter", "find", "any", "all", "count", "sort", "sortBy", "reverse", "concat", "slice", "range", "unique", "flatten", "chunk",
        "keys", "values", "min", "max", "sum", "abs", "round", "floor", "ceil", "formatNumber", "withKey", "without", "fieldErrors", "zIndex", "zIndexNext",
        "zIndexRelease", "validate", "navigate", "isAllowed", "is_allowed"
    };

    /// <summary>Throws when the assembly refers to anything that isn't in the list, naming it.</summary>
    public static void Check(byte[] assembly)
    {
        if (Refused(assembly) is { } what)
            throw new InvalidOperationException($"a demo may only compute and render its page: it can't use {what}");
    }

    /// <summary>The first thing the assembly uses that a demo may not; null when there is none.</summary>
    internal static string? Refused(byte[] assembly)
    {
        using var pe = new PEReader(new MemoryStream(assembly));
        var md = pe.GetMetadataReader();
        if (md.GetTableRowCount(TableIndex.ModuleRef) > 0) return "native libraries";
        foreach (var h in md.MethodDefinitions)
        {
            var m = md.GetMethodDefinition(h);
            // A body in anything but IL, or none where there should be one: extern, P/Invoke, internal calls
            if ((m.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0
                || (m.ImplAttributes & (System.Reflection.MethodImplAttributes.CodeTypeMask | System.Reflection.MethodImplAttributes.InternalCall | System.Reflection.MethodImplAttributes.Unmanaged)) is not (0 or System.Reflection.MethodImplAttributes.Runtime))
                return "native methods (" + md.GetString(m.Name) + ")";
            if (m.RelativeVirtualAddress == 0 && (m.Attributes & System.Reflection.MethodAttributes.Abstract) == 0 && (m.ImplAttributes & System.Reflection.MethodImplAttributes.Runtime) == 0)
                return "methods without code (" + md.GetString(m.Name) + ")";
        }
        // The runtime goes by the names of some types (UnsafeAccessorAttribute, IgnoresAccessChecksToAttribute): the demo's own
        // may not have them. And its first type is where a module initializer is.
        foreach (var h in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(h);
            string ns = md.GetString(t.Namespace);
            if (Regex.IsMatch(ns, @"\A(System|Microsoft)(\.|\z)") && !(ns == "Microsoft.CodeAnalysis" && md.GetString(t.Name) == "EmbeddedAttribute")) return $"a type of its own called {ns}.{md.GetString(t.Name)}";
            if (md.GetString(t.Name) == "<Module>" && t.GetMethods().Count > 0) return "a module initializer";
        }
        // A call through a function pointer names no method that could be looked up here
        for (int row = 1; row <= md.GetTableRowCount(TableIndex.StandAloneSig); row++)
            if (md.GetStandaloneSignature(MetadataTokens.StandaloneSignatureHandle(row)).GetKind() == StandaloneSignatureKind.Method) return "function pointers";
        foreach (var h in md.TypeReferences)
        {
            string type = NameOf(md, h);
            if (!Known(type)) return type;
        }
        var compilers = new HashSet<EntityHandle>();
        foreach (var h in md.MemberReferences)
        {
            var member = md.GetMemberReference(h);
            string name = md.GetString(member.Name);
            string? type = member.Parent.Kind switch
            {
                HandleKind.TypeReference => NameOf(md, (TypeReferenceHandle)member.Parent),
                HandleKind.TypeSpecification => GenericOwner(md, (TypeSpecificationHandle)member.Parent),
                HandleKind.TypeDefinition or HandleKind.MethodDefinition => null, // its own
                _ => "native libraries"
            };
            if (type is null) continue;
            if (CompilersOwn.TryGetValue(type, out var own))
            {
                if (!own.Contains(name)) return $"{type}.{name}";
                compilers.Add(h);
            }
            if (type == "LynServer.Runtime.LynBase" ? !Helpers.Contains(name) : Members.TryGetValue(type, out var only) && !only.Contains(name)) return $"{type}.{name}";
        }
        return compilers.Count == 0 ? null : OutsideCompilersClass(pe, md, compilers);
    }

    /// <summary>The first method that isn't in the compiler's own class and names one of these members; null when there is none.</summary>
    private static string? OutsideCompilersClass(PEReader pe, MetadataReader md, HashSet<EntityHandle> members)
    {
        var tokens = members.Select(m => MetadataTokens.GetToken(m)).ToList();
        for (int row = 1; row <= md.GetTableRowCount(TableIndex.MethodSpec); row++)
        {
            var spec = MetadataTokens.MethodSpecificationHandle(row);
            if (members.Contains(md.GetMethodSpecification(spec).Method)) tokens.Add(MetadataTokens.GetToken(spec));
        }
        foreach (var h in md.MethodDefinitions)
        {
            var m = md.GetMethodDefinition(h);
            if (m.RelativeVirtualAddress == 0 || md.GetString(md.GetTypeDefinition(m.GetDeclaringType()).Name) == CompilersClass) continue;
            // An instruction holds the token of what it uses as four bytes: looked for at every place, instruction or not
            byte[] code = pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes() ?? Array.Empty<byte>();
            for (int i = 0; i + 4 <= code.Length; i++)
                if (tokens.Contains(BitConverter.ToInt32(code, i))) return "unsafe memory access (" + md.GetString(m.Name) + ")";
        }
        return null;
    }

    private static bool Known(string type) =>
        Types.Contains(type) || Regex.IsMatch(type, @"\ASystem\.Runtime\.CompilerServices\.InlineArray\d+`1\z") || CompilersOwn.ContainsKey(type) || Members.ContainsKey(type) || type == "LynServer.Runtime.LynBase" || Namespaces.Contains(type[..Math.Max(0, type.LastIndexOf('.'))])
        || type.StartsWith("System.Func`", StringComparison.Ordinal) || type.StartsWith("System.Action`", StringComparison.Ordinal)
        || type.StartsWith("System.ValueTuple", StringComparison.Ordinal) || type.StartsWith("System.Tuple", StringComparison.Ordinal);

    /// <summary>A type's namespace and name; for a nested type those of the outermost, which decides.</summary>
    private static string NameOf(MetadataReader md, TypeReferenceHandle h)
    {
        var t = md.GetTypeReference(h);
        while (t.ResolutionScope.Kind == HandleKind.TypeReference) t = md.GetTypeReference((TypeReferenceHandle)t.ResolutionScope);
        string ns = md.GetString(t.Namespace);
        return ns.Length == 0 ? md.GetString(t.Name) : ns + "." + md.GetString(t.Name);
    }

    /// <summary>The generic type of a TypeSpec such as <c>Task&lt;string&gt;</c>, when another assembly has it.</summary>
    private static string? GenericOwner(MetadataReader md, TypeSpecificationHandle h)
    {
        var sig = md.GetBlobReader(md.GetTypeSpecification(h).Signature);
        if (sig.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null; // an array, or a type parameter
        sig.ReadSignatureTypeCode(); // class or value type
        var type = sig.ReadTypeHandle();
        return type.Kind == HandleKind.TypeReference ? NameOf(md, (TypeReferenceHandle)type) : null;
    }
}
