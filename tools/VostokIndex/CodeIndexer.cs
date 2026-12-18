using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace VostokIndex;

public static class CodeIndexer
{
    private static readonly Regex FxUniformRx = new(
        @"^\s*(?:uniform\s+)?(?:float[1-4](?:x[1-4])?|int[1-4]?|bool|matrix|Texture2D|sampler\w*)\s+([A-Za-z_]\w*)(?:\s*\[\s*\d+\s*\])?\s*(?::|;|=)",
        RegexOptions.Compiled);

    private static readonly Regex FxTechRx = new(
        @"^\s*(?:technique|pass)\s+([A-Za-z_]\w*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CsParamRx = new(
        @"Parameters\s*\[\s*""([^""]+)""\s*\]",
        RegexOptions.Compiled);

    private static readonly Regex CsMgfxoRx = new(
        @"""([^""]*\.mgfxo|[^""]*_(?:dx11|opengl))""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public sealed record BuildResult(
        List<SymbolEntry> Symbols,
        List<HarmonyHookEntry> HarmonyHooks,
        List<ShaderBindingEntry> ShaderBindings,
        List<RefEntry> Refs,
        int CsFileCount,
        int FxFileCount);

    public static BuildResult IndexRepository(string repoRoot)
    {
        var sourceDir = Path.Combine(repoRoot, "Source");
        var csFiles = Directory.Exists(sourceDir)
            ? Directory.EnumerateFiles(sourceDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();

        var symbols = new ConcurrentBag<SymbolEntry>();
        var hooks = new ConcurrentBag<HarmonyHookEntry>();
        var shaderBindings = new ConcurrentBag<ShaderBindingEntry>();
        var refs = new ConcurrentBag<RefEntry>();

        Parallel.ForEach(csFiles, file =>
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var subsystem = GetSubsystem(rel);
            var text = File.ReadAllText(file);
            var tree = CSharpSyntaxTree.ParseText(text, path: rel);
            var root = tree.GetCompilationUnitRoot();

            ExtractFromSyntaxTree(root, rel, subsystem, symbols, hooks, refs);
            ExtractShaderRefsFromCs(text, rel, shaderBindings);
        });

        // Index .fx shaders in Shaders/ and Content/Vehicles/Shaders/
        var fxDirs = new[] { Path.Combine(repoRoot, "Shaders"), Path.Combine(repoRoot, "Content", "Vehicles", "Shaders") };
        var fxFiles = fxDirs
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.fx", SearchOption.TopDirectoryOnly))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var fx in fxFiles)
        {
            var rel = Path.GetRelativePath(repoRoot, fx).Replace('\\', '/');
            var shaderName = Path.GetFileNameWithoutExtension(fx);
            var lines = File.ReadAllLines(fx);
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var um = FxUniformRx.Match(line);
                if (um.Success)
                {
                    shaderBindings.Add(new ShaderBindingEntry(shaderName, um.Groups[1].Value, rel, i + 1, "fx_param"));
                    continue;
                }
                var tm = FxTechRx.Match(line);
                if (tm.Success)
                {
                    shaderBindings.Add(new ShaderBindingEntry(shaderName, tm.Groups[1].Value, rel, i + 1, "fx_tech"));
                }
            }
        }

        return new BuildResult(
            symbols.OrderBy(s => s.File, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.StartLine).ToList(),
            hooks.OrderBy(h => h.TargetType, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.TargetMethod, StringComparer.OrdinalIgnoreCase).ToList(),
            shaderBindings.OrderBy(b => b.ShaderName, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Line).ToList(),
            refs.OrderBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.File, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Line).ToList(),
            csFiles.Length,
            fxFiles.Length);
    }

    private static string GetSubsystem(string relPath)
    {
        // Source/Shared/Weather/Snow/SnowField.cs -> Shared/Weather/Snow
        var parts = relPath.Split('/');
        if (parts.Length >= 5 && parts[0].Equals("Source", StringComparison.OrdinalIgnoreCase))
            return $"{parts[1]}/{parts[2]}/{parts[3]}";
        if (parts.Length >= 4 && parts[0].Equals("Source", StringComparison.OrdinalIgnoreCase))
            return $"{parts[1]}/{parts[2]}";
        if (parts.Length >= 2)
            return $"{parts[0]}/{parts[1]}";
        return parts[0];
    }

    private static void ExtractShaderRefsFromCs(string text, string rel, ConcurrentBag<ShaderBindingEntry> bag)
    {
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Contains("Parameters", StringComparison.Ordinal))
            {
                foreach (Match m in CsParamRx.Matches(line))
                    bag.Add(new ShaderBindingEntry("*", m.Groups[1].Value, rel, i + 1, "cs_param"));
            }
            if (line.Contains("mgfxo", StringComparison.OrdinalIgnoreCase) || line.Contains("_dx11", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Match m in CsMgfxoRx.Matches(line))
                    bag.Add(new ShaderBindingEntry(Path.GetFileNameWithoutExtension(m.Groups[1].Value), m.Groups[1].Value, rel, i + 1, "cs_load"));
            }
        }
    }

    private static void ExtractFromSyntaxTree(
        CompilationUnitSyntax root,
        string rel,
        string subsystem,
        ConcurrentBag<SymbolEntry> symbols,
        ConcurrentBag<HarmonyHookEntry> hooks,
        ConcurrentBag<RefEntry> refs)
    {
        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var ns = GetNamespace(typeDecl);
            var typeName = GetNestedTypeName(typeDecl);
            var fqn = string.IsNullOrEmpty(ns) ? typeName : $"{ns}.{typeName}";
            var span = typeDecl.GetLocation().GetLineSpan();
            var start = span.StartLinePosition.Line + 1;
            var end = span.EndLinePosition.Line + 1;
            var kind = typeDecl switch
            {
                ClassDeclarationSyntax => "class",
                StructDeclarationSyntax => "struct",
                RecordDeclarationSyntax => "record",
                InterfaceDeclarationSyntax => "interface",
                EnumDeclarationSyntax => "enum",
                _ => "type"
            };
            var baseList = typeDecl.BaseList is null ? "" : " : " + string.Join(", ", typeDecl.BaseList.Types.Select(t => t.ToString()));
            var mods = typeDecl.Modifiers.ToString();
            symbols.Add(new SymbolEntry(fqn, kind, rel, start, end, subsystem, $"{mods} {kind} {typeName}{baseList}".Trim()));

            // Check class-level [HarmonyPatch(...)]
            var (classTargetType, classTargetMethod) = ParseHarmonyPatchAttrs(typeDecl.AttributeLists);

            if (typeDecl is not TypeDeclarationSyntax tds) continue;

            foreach (var member in tds.Members)
            {
                var mSpan = member.GetLocation().GetLineSpan();
                var mStart = mSpan.StartLinePosition.Line + 1;
                var mEnd = mSpan.EndLinePosition.Line + 1;

                switch (member)
                {
                    case MethodDeclarationSyntax md:
                    {
                        var mName = md.Identifier.Text;
                        var mSig = $"{md.Modifiers} {md.ReturnType} {mName}{md.TypeParameterList}{md.ParameterList}".Trim();
                        symbols.Add(new SymbolEntry($"{fqn}.{mName}", "method", rel, mStart, mEnd, subsystem, Compact(mSig)));
                        CheckMethodHarmony(fqn, mName, rel, mStart, md.AttributeLists, classTargetType, classTargetMethod, hooks);
                        break;
                    }
                    case ConstructorDeclarationSyntax cd:
                    {
                        var mSig = $"{cd.Modifiers} {cd.Identifier.Text}{cd.ParameterList}".Trim();
                        symbols.Add(new SymbolEntry($"{fqn}..ctor", "ctor", rel, mStart, mEnd, subsystem, Compact(mSig)));
                        break;
                    }
                    case PropertyDeclarationSyntax pd:
                    {
                        var pName = pd.Identifier.Text;
                        var pSig = $"{pd.Modifiers} {pd.Type} {pName}".Trim();
                        symbols.Add(new SymbolEntry($"{fqn}.{pName}", "prop", rel, mStart, mEnd, subsystem, Compact(pSig)));
                        break;
                    }
                    case FieldDeclarationSyntax fd:
                    {
                        foreach (var v in fd.Declaration.Variables)
                        {
                            var fName = v.Identifier.Text;
                            var fSig = $"{fd.Modifiers} {fd.Declaration.Type} {fName}".Trim();
                            symbols.Add(new SymbolEntry($"{fqn}.{fName}", "field", rel, mStart, mEnd, subsystem, Compact(fSig)));
                        }
                        break;
                    }
                }
            }

            // Collect imperative Harmony.Patch(...) calls and method invocations inside this type
            var seenRefs = new HashSet<(string, int)>();
            foreach (var inv in tds.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var invLine = inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                string? invokedName = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
                    IdentifierNameSyntax id => id.Identifier.Text,
                    _ => null
                };
                if (string.IsNullOrEmpty(invokedName) || invokedName.Length < 3) continue;

                if (invokedName is "Patch" && inv.Expression.ToString().Contains("harmony", StringComparison.OrdinalIgnoreCase))
                {
                    var argStr = Compact(inv.ArgumentList.ToString());
                    var (tType, tMethod, pKind) = ParseImperativeHarmonyArgs(argStr);
                    hooks.Add(new HarmonyHookEntry(fqn, "(imperative)", rel, invLine, tType, tMethod, pKind));
                }

                // Skip noisy BCL/primitive method names in ref graph
                if (IsNoisyMethod(invokedName)) continue;
                if (seenRefs.Add((invokedName, invLine)))
                {
                    refs.Add(new RefEntry(invokedName, rel, invLine, fqn));
                }
            }
        }
    }

    private static void CheckMethodHarmony(
        string patchClass,
        string patchMethod,
        string rel,
        int line,
        SyntaxList<AttributeListSyntax> attrLists,
        string? classTargetType,
        string? classTargetMethod,
        ConcurrentBag<HarmonyHookEntry> hooks)
    {
        var (mTargetType, mTargetMethod) = ParseHarmonyPatchAttrs(attrLists);
        var patchKind = GetHarmonyKind(attrLists, patchMethod);

        if (patchKind != null || mTargetType != null || mTargetMethod != null)
        {
            var tType = mTargetType ?? classTargetType ?? "(unknown)";
            var tMethod = mTargetMethod ?? classTargetMethod ?? "(ctor/unknown)";
            if (tType != "(unknown)" || patchKind != null)
            {
                hooks.Add(new HarmonyHookEntry(patchClass, patchMethod, rel, line, tType, tMethod, patchKind ?? "Patch"));
            }
        }
    }

    private static (string? targetType, string? targetMethod) ParseHarmonyPatchAttrs(SyntaxList<AttributeListSyntax> lists)
    {
        string? targetType = null;
        string? targetMethod = null;
        foreach (var al in lists)
        {
            foreach (var attr in al.Attributes)
            {
                var name = attr.Name.ToString();
                if (!name.Contains("HarmonyPatch", StringComparison.Ordinal)) continue;
                if (attr.ArgumentList == null) continue;
                foreach (var arg in attr.ArgumentList.Arguments)
                {
                    switch (arg.Expression)
                    {
                        case TypeOfExpressionSyntax toe:
                            targetType ??= toe.Type.ToString();
                            break;
                        case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression):
                            targetMethod ??= lit.Token.ValueText;
                            break;
                        case InvocationExpressionSyntax inv when inv.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }:
                            var nArg = inv.ArgumentList.Arguments.FirstOrDefault()?.ToString();
                            if (!string.IsNullOrEmpty(nArg))
                            {
                                var lastDot = nArg.LastIndexOf('.');
                                targetMethod ??= lastDot >= 0 ? nArg[(lastDot + 1)..] : nArg;
                            }
                            break;
                    }
                }
            }
        }
        return (targetType, targetMethod);
    }

    private static readonly Regex ImpMethodRx = new(
        @"AccessTools\.Method\s*\(\s*typeof\s*\(\s*([^)]+)\s*\)\s*,\s*(?:""([^""]+)""|nameof\s*\(\s*(?:[^.)]+\.)*([A-Za-z_]\w*)\s*\))",
        RegexOptions.Compiled);

    private static readonly Regex ImpCtorRx = new(
        @"AccessTools\.Constructor\s*\(\s*typeof\s*\(\s*([^)]+)\s*\)",
        RegexOptions.Compiled);

    private static (string targetType, string targetMethod, string patchKind) ParseImperativeHarmonyArgs(string argStr)
    {
        string kind = argStr.Contains("transpiler:", StringComparison.OrdinalIgnoreCase) ? "Transpiler"
            : argStr.Contains("finalizer:", StringComparison.OrdinalIgnoreCase) ? "Finalizer"
            : argStr.Contains("prefix:", StringComparison.OrdinalIgnoreCase) && argStr.Contains("postfix:", StringComparison.OrdinalIgnoreCase) ? "Prefix+Postfix"
            : argStr.Contains("prefix:", StringComparison.OrdinalIgnoreCase) ? "Prefix"
            : argStr.Contains("postfix:", StringComparison.OrdinalIgnoreCase) ? "Postfix"
            : "ImperativePatch";

        var mm = ImpMethodRx.Match(argStr);
        if (mm.Success)
        {
            var t = mm.Groups[1].Value.Trim();
            var m = mm.Groups[2].Success ? mm.Groups[2].Value : mm.Groups[3].Value;
            return (t, m, kind);
        }
        var cm = ImpCtorRx.Match(argStr);
        if (cm.Success)
            return (cm.Groups[1].Value.Trim(), ".ctor", kind);

        return ("(manual)", argStr.Length > 100 ? argStr[..100] : argStr, kind);
    }

    private static string? GetHarmonyKind(SyntaxList<AttributeListSyntax> lists, string methodName)
    {
        foreach (var al in lists)
        {
            foreach (var attr in al.Attributes)
            {
                var n = attr.Name.ToString();
                if (n.Contains("HarmonyPrefix", StringComparison.Ordinal)) return "Prefix";
                if (n.Contains("HarmonyPostfix", StringComparison.Ordinal)) return "Postfix";
                if (n.Contains("HarmonyTranspiler", StringComparison.Ordinal)) return "Transpiler";
                if (n.Contains("HarmonyFinalizer", StringComparison.Ordinal)) return "Finalizer";
            }
        }
        if (methodName is "Prefix" or "Postfix" or "Transpiler" or "Finalizer") return methodName;
        return null;
    }

    public static List<string> CheckClampSafety(string repoRoot, IReadOnlyList<string>? filesFilter)
    {
        var issues = new List<string>();
        var files = filesFilter is { Count: > 0 }
            ? filesFilter.Select(f => Path.IsPathRooted(f) ? f : Path.Combine(repoRoot, f)).Where(File.Exists).ToArray()
            : Directory.EnumerateFiles(Path.Combine(repoRoot, "Source"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
                .ToArray();

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: rel);
            var root = tree.GetCompilationUnitRoot();
            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (inv.Expression is not MemberAccessExpressionSyntax ma) continue;
                if (ma.Name.Identifier.Text != "Clamp") continue;
                var recv = ma.Expression.ToString();
                if (recv is not ("Math" or "MathF" or "MathHelper" or "System.Math" or "System.MathF")) continue;
                if (inv.ArgumentList.Arguments.Count != 3) continue;

                var minExpr = inv.ArgumentList.Arguments[1].Expression;
                var maxExpr = inv.ArgumentList.Arguments[2].Expression;
                var minIsConst = TryGetNumericConstant(minExpr, out var minV);
                var maxIsConst = TryGetNumericConstant(maxExpr, out var maxV);
                var line = inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

                if (minIsConst && maxIsConst)
                {
                    if (minV > maxV)
                        issues.Add($"[CLAMP-ERROR] {rel}:{line} — inverted bounds min={minV} > max={maxV} in `{Compact(inv.ToString())}`");
                }
                else if (!minIsConst && maxIsConst)
                {
                    // Dynamic min with constant max (e.g. freecam): if dynamic min > max at runtime, Math.Clamp throws ArgumentException
                    var minTxt = Compact(minExpr.ToString());
                    if (!minTxt.Contains("Min(", StringComparison.Ordinal) && !minTxt.Contains("Clamp(", StringComparison.Ordinal))
                        issues.Add($"[CLAMP-WARN] {rel}:{line} — dynamic min (`{minTxt}`) with constant max={maxV} (unguarded min > max throws ArgumentException) in `{Compact(inv.ToString())}`");
                }
            }
        }
        return issues;
    }

    private static bool TryGetNumericConstant(ExpressionSyntax expr, out double value)
    {
        value = 0;
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.NumericLiteralExpression) && lit.Token.Value is IConvertible conv)
        {
            value = conv.ToDouble(CultureInfo.InvariantCulture);
            return true;
        }
        if (expr is PrefixUnaryExpressionSyntax pre && pre.IsKind(SyntaxKind.UnaryMinusExpression) && TryGetNumericConstant(pre.Operand, out var inner))
        {
            value = -inner;
            return true;
        }
        return false;
    }

    private static string GetNamespace(SyntaxNode node)
    {
        var parts = new Stack<string>();
        for (var cur = node.Parent; cur != null; cur = cur.Parent)
        {
            if (cur is BaseNamespaceDeclarationSyntax ns)
                parts.Push(ns.Name.ToString());
        }
        return string.Join(".", parts);
    }

    private static string GetNestedTypeName(BaseTypeDeclarationSyntax decl)
    {
        var parts = new Stack<string>();
        for (SyntaxNode? cur = decl; cur != null; cur = cur.Parent)
        {
            if (cur is BaseTypeDeclarationSyntax bt)
                parts.Push(bt.Identifier.Text);
        }
        return string.Join(".", parts);
    }

    private static string Compact(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static bool IsNoisyMethod(string name) => name is
        "ToString" or "Equals" or "GetHashCode" or "GetType" or "Add" or "Remove" or "Clear" or "Contains"
        or "TryGetValue" or "Count" or "Length" or "Select" or "Where" or "First" or "FirstOrDefault"
        or "ToList" or "ToArray" or "Clamp" or "Min" or "Max" or "Abs" or "Lerp" or "Floor" or "Ceiling"
        or "Round" or "Sqrt" or "Sin" or "Cos" or "Atan2" or "IsNullOrEmpty" or "IsNullOrWhiteSpace"
        or "Format" or "Append" or "AppendLine" or "Write" or "Read" or "Dispose" or "Invoke" or "Log";
}
