using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynSkills.Contracts;
using System.Text;
using System.Text.Json;

namespace RoslynSkills.Core.Commands;

/// <summary>
/// Named-anchor Roslyn syntax operations for <see cref="EditTransactionCommand"/>:
/// <c>add_using</c>, <c>remove_using</c>, <c>add_member</c>, <c>replace_member</c>,
/// <c>remove_member</c>, and <c>replace_in_member</c>.
/// </summary>
internal static class SyntaxAnchoredTransactionOps
{
    public static readonly string[] SupportedKinds =
    [
        "add_using",
        "remove_using",
        "add_member",
        "replace_member",
        "remove_member",
        "replace_in_member",
    ];

    public static bool IsSupportedKind(string operationKind)
        => operationKind is "add_using"
            or "remove_using"
            or "add_member"
            or "replace_member"
            or "remove_member"
            or "replace_in_member";

    public static void ValidateOperation(
        string operationKind,
        JsonElement op,
        int index,
        List<CommandError> errors)
    {
        switch (operationKind)
        {
            case "add_using":
                if (GetOptionalString(op, "namespace", "using", "using_directive") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (add_using) requires non-empty string property 'namespace' (or alias 'using'/'using_directive')."));
                }

                InputParsing.ValidateOptionalBool(op, "static", errors);
                InputParsing.ValidateOptionalBool(op, "global", errors);
                ValidateOptionalStringProp(op, "alias", index, errors);
                break;

            case "remove_using":
                if (GetOptionalString(op, "namespace", "using", "using_directive") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (remove_using) requires non-empty string property 'namespace' (or alias 'using'/'using_directive')."));
                }

                break;

            case "add_member":
                if (GetOptionalString(op, "member_declaration", "new_text", "declaration", "code") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (add_member) requires non-empty string property 'member_declaration' (or alias 'new_text'/'declaration')."));
                }

                ValidateOptionalStringProp(op, "type_name", index, errors);
                ValidateOptionalStringProp(op, "after_member", index, errors);
                ValidateOptionalStringProp(op, "before_member", index, errors);
                ValidateOptionalStringArrayProp(op, "parameter_types", index, errors);
                InputParsing.ValidateOptionalInt(op, "overload_index", errors, minValue: 0, maxValue: 1000);
                if (GetOptionalString(op, "position") is { } addPos &&
                    addPos is not ("start" or "end" or "before" or "after") &&
                    !addPos.Equals("start", StringComparison.OrdinalIgnoreCase) &&
                    !addPos.Equals("end", StringComparison.OrdinalIgnoreCase) &&
                    !addPos.Equals("before", StringComparison.OrdinalIgnoreCase) &&
                    !addPos.Equals("after", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (add_member) property 'position' must be 'end', 'start', 'before', or 'after'."));
                }

                break;

            case "replace_member":
                if (GetOptionalString(op, "member_name", "symbol", "member") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (replace_member) requires non-empty string property 'member_name' (or alias 'symbol'/'member')."));
                }

                if (GetOptionalString(op, "new_text", "member_declaration", "new_body", "declaration", "code") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (replace_member) requires non-empty string property 'new_text' (or alias 'member_declaration'/'new_body')."));
                }

                ValidateOptionalStringProp(op, "type_name", index, errors);
                ValidateOptionalStringArrayProp(op, "parameter_types", index, errors);
                InputParsing.ValidateOptionalInt(op, "overload_index", errors, minValue: 0, maxValue: 1000);
                ValidateOptionalMode(op, index, errors);
                break;

            case "remove_member":
                if (GetOptionalString(op, "member_name", "symbol", "member") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (remove_member) requires non-empty string property 'member_name' (or alias 'symbol'/'member')."));
                }

                ValidateOptionalStringProp(op, "type_name", index, errors);
                ValidateOptionalStringArrayProp(op, "parameter_types", index, errors);
                InputParsing.ValidateOptionalInt(op, "overload_index", errors, minValue: 0, maxValue: 1000);
                break;

            case "replace_in_member":
                if (GetOptionalString(op, "member_name", "symbol", "member") is null)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (replace_in_member) requires non-empty string property 'member_name' (or alias 'symbol'/'member')."));
                }

                if (!(TryGetRawString(op, "old_text", out string oldText) || TryGetRawString(op, "old", out oldText)) || oldText.Length == 0)
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (replace_in_member) requires non-empty string property 'old_text' (or alias 'old')."));
                }

                if (!(TryGetRawString(op, "new_text", out _) || TryGetRawString(op, "new", out _)))
                {
                    errors.Add(new CommandError(
                        "invalid_input",
                        $"Operation at index {index} (replace_in_member) requires string property 'new_text' (or alias 'new')."));
                }

                ValidateOptionalStringProp(op, "type_name", index, errors);
                ValidateOptionalStringArrayProp(op, "parameter_types", index, errors);
                InputParsing.ValidateOptionalInt(op, "overload_index", errors, minValue: 0, maxValue: 1000);
                ValidateOptionalMode(op, index, errors);
                InputParsing.ValidateOptionalBool(op, "replace_all", errors);
                break;
        }
    }

    public static SyntaxOpResult Apply(
        string operationKind,
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        return operationKind switch
        {
            "add_using" => ApplyAddUsing(op, index, filePath, currentText, snapshot, cancellationToken),
            "remove_using" => ApplyRemoveUsing(op, index, filePath, currentText, snapshot, cancellationToken),
            "add_member" => ApplyAddMember(op, index, filePath, currentText, snapshot, cancellationToken),
            "replace_member" => ApplyReplaceMember(op, index, filePath, currentText, snapshot, cancellationToken),
            "remove_member" => ApplyRemoveMember(op, index, filePath, currentText, snapshot, cancellationToken),
            "replace_in_member" => ApplyReplaceInMember(op, index, filePath, currentText, snapshot, cancellationToken),
            _ => SyntaxOpResult.Fail(currentText, new CommandError("invalid_input", $"Unsupported syntax operation '{operationKind}'.")),
        };
    }

    private static SyntaxOpResult ApplyAddUsing(
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string raw = GetOptionalString(op, "namespace", "using", "using_directive")!;
        bool explicitStatic = InputParsing.GetOptionalBool(op, "static", defaultValue: false);
        bool explicitGlobal = InputParsing.GetOptionalBool(op, "global", defaultValue: false);
        string? explicitAlias = GetOptionalString(op, "alias");

        if (!TryBuildUsingDirective(raw, explicitGlobal, explicitStatic, explicitAlias, out string directiveLine, out UsingSpec spec, out string? syntaxError))
        {
            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("invalid_syntax", $"Operation {index} (add_using) could not parse using directive '{raw}': {syntaxError}"),
                targetNamespace: raw);
        }

        SyntaxTree tree = CSharpSyntaxTree.ParseText(currentText, path: filePath, cancellationToken: cancellationToken);
        CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(cancellationToken);

        // Determine where existing usings live (top-level or inside a block-scoped namespace).
        SyntaxList<UsingDirectiveSyntax> targetUsings = root.Usings;
        string indent = string.Empty;
        if (!spec.IsGlobal && targetUsings.Count == 0)
        {
            NamespaceDeclarationSyntax? blockNs = root.Members.OfType<NamespaceDeclarationSyntax>().FirstOrDefault(ns => ns.Usings.Count > 0);
            if (blockNs is not null)
            {
                targetUsings = blockNs.Usings;
                indent = GetLineIndent(currentText, blockNs.Usings[0].SpanStart);
            }
        }

        // Idempotent check across top-level and namespace-level usings.
        foreach (UsingDirectiveSyntax existing in targetUsings)
        {
            if (string.Equals(NormalizeUsingDirective(existing), spec.NormalizedDirective, StringComparison.Ordinal))
            {
                return SyntaxOpResult.Success(currentText, changed: false, targetNamespace: spec.TargetName);
            }
        }

        string lineEnding = snapshot.LineEnding;
        string formattedDirective = indent + directiveLine;

        if (targetUsings.Count > 0)
        {
            List<UsingDirectiveSyntax> sameGroup = targetUsings
                .Where(u => IsGlobalUsing(u) == spec.IsGlobal && (u.Alias is not null) == (spec.Alias is not null))
                .ToList();

            if (sameGroup.Count > 0)
            {
                // If existing same-group usings are sorted alphabetically, insert in sorted order; otherwise append after last.
                bool isSorted = true;
                for (int i = 1; i < sameGroup.Count; i++)
                {
                    if (StringComparer.Ordinal.Compare(GetUsingSortKey(sameGroup[i - 1]), GetUsingSortKey(sameGroup[i])) > 0)
                    {
                        isSorted = false;
                        break;
                    }
                }

                if (isSorted)
                {
                    string newSortKey = GetUsingSortKey(spec);
                    UsingDirectiveSyntax? insertBefore = sameGroup.FirstOrDefault(
                        u => StringComparer.Ordinal.Compare(newSortKey, GetUsingSortKey(u)) < 0);
                    if (insertBefore is not null)
                    {
                        TextLine line = currentText.Lines.GetLineFromPosition(insertBefore.SpanStart);
                        SourceText after = currentText.WithChanges(new TextChange(new TextSpan(line.Start, 0), formattedDirective + lineEnding));
                        return SyntaxOpResult.Success(after, changed: true, targetNamespace: spec.TargetName);
                    }
                }

                UsingDirectiveSyntax lastInGroup = sameGroup[^1];
                SourceText afterGroup = InsertLineAfterNode(currentText, lastInGroup, formattedDirective, lineEnding);
                return SyntaxOpResult.Success(afterGroup, changed: true, targetNamespace: spec.TargetName);
            }

            if (spec.IsGlobal)
            {
                TextLine firstLine = currentText.Lines.GetLineFromPosition(targetUsings[0].SpanStart);
                SourceText after = currentText.WithChanges(new TextChange(new TextSpan(firstLine.Start, 0), formattedDirective + lineEnding));
                return SyntaxOpResult.Success(after, changed: true, targetNamespace: spec.TargetName);
            }

            UsingDirectiveSyntax lastUsing = targetUsings[^1];
            SourceText afterLast = InsertLineAfterNode(currentText, lastUsing, formattedDirective, lineEnding);
            return SyntaxOpResult.Success(afterLast, changed: true, targetNamespace: spec.TargetName);
        }

        // No existing usings: place after any leading file header comments / #nullable / #pragma directives.
        int insertOffset = FindTopOfFileUsingInsertionOffset(currentText, root);
        bool hasFollowingContent = insertOffset < currentText.Length && !string.IsNullOrWhiteSpace(currentText.ToString(TextSpan.FromBounds(insertOffset, currentText.Length)));
        string prefix = insertOffset > 0 && currentText[insertOffset - 1] != '\n' ? lineEnding : string.Empty;
        string suffix = hasFollowingContent && !StartsWithBlankLine(currentText, insertOffset)
            ? lineEnding + lineEnding
            : lineEnding;
        SourceText updated = currentText.WithChanges(new TextChange(new TextSpan(insertOffset, 0), prefix + formattedDirective + suffix));
        return SyntaxOpResult.Success(updated, changed: true, targetNamespace: spec.TargetName);
    }

    private static SyntaxOpResult ApplyRemoveUsing(
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string raw = GetOptionalString(op, "namespace", "using", "using_directive")!;
        string cleaned = raw.Trim().TrimEnd(';').Trim();
        TryBuildUsingDirective(raw, isGlobal: false, isStatic: false, alias: null, out _, out UsingSpec spec, out _);

        SyntaxTree tree = CSharpSyntaxTree.ParseText(currentText, path: filePath, cancellationToken: cancellationToken);
        CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(cancellationToken);

        List<UsingDirectiveSyntax> allUsings = root.Usings.ToList();
        foreach (BaseNamespaceDeclarationSyntax ns in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
        {
            allUsings.AddRange(ns.Usings);
        }

        UsingDirectiveSyntax? match = allUsings.FirstOrDefault(u =>
        {
            string normalizedFull = NormalizeUsingDirective(u);
            if (!string.IsNullOrEmpty(spec.NormalizedDirective) &&
                string.Equals(normalizedFull, spec.NormalizedDirective, StringComparison.Ordinal))
            {
                return true;
            }

            string targetOnly = u.NamespaceOrType.ToString().Trim();
            if (string.Equals(targetOnly, cleaned, StringComparison.Ordinal))
            {
                return true;
            }

            if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) &&
                string.Equals("static " + targetOnly, cleaned, StringComparison.Ordinal))
            {
                return true;
            }

            if (u.Alias is not null)
            {
                string aliased = $"{u.Alias.Name.Identifier.ValueText} = {targetOnly}";
                if (string.Equals(aliased, cleaned, StringComparison.Ordinal) ||
                    string.Equals(u.Alias.Name.Identifier.ValueText, cleaned, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        });

        if (match is null)
        {
            return SyntaxOpResult.Success(currentText, changed: false, targetNamespace: cleaned);
        }

        TextLine startLine = currentText.Lines.GetLineFromPosition(match.SpanStart);
        TextLine endLine = currentText.Lines.GetLineFromPosition(match.Span.End);
        string lineText = currentText.ToString(TextSpan.FromBounds(startLine.Start, endLine.End)).Trim();
        TextSpan removeSpan = string.Equals(lineText, currentText.ToString(match.Span).Trim(), StringComparison.Ordinal)
            ? TextSpan.FromBounds(startLine.Start, endLine.EndIncludingLineBreak)
            : match.Span;

        SourceText after = currentText.WithChanges(new TextChange(removeSpan, string.Empty));
        return SyntaxOpResult.Success(after, changed: true, targetNamespace: match.NamespaceOrType.ToString().Trim());
    }

    private static SyntaxOpResult ApplyAddMember(
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string rawDeclaration = GetOptionalString(op, "member_declaration", "new_text", "declaration", "code")!;
        string? typeName = GetOptionalString(op, "type_name");
        string? afterMember = GetOptionalString(op, "after_member");
        string? beforeMember = GetOptionalString(op, "before_member");
        string position = (GetOptionalString(op, "position") ?? "end").Trim().ToLowerInvariant();
        string[]? parameterTypes = GetOptionalStringArray(op, "parameter_types");
        int? overloadIndex = GetOptionalInt(op, "overload_index");

        MemberDeclarationSyntax? parsedMember = SyntaxFactory.ParseMemberDeclaration(rawDeclaration);
        if (parsedMember is null || parsedMember.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            string diagMsg = parsedMember is null
                ? "could not be parsed as a C# member declaration."
                : string.Join("; ", parsedMember.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.GetMessage()).Take(3));
            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("invalid_syntax", $"Operation {index} (add_member) member_declaration is not valid C#: {diagMsg}"));
        }

        SyntaxTree tree = CSharpSyntaxTree.ParseText(currentText, path: filePath, cancellationToken: cancellationToken);
        CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(cancellationToken);

        MemberDeclarationSyntax? anchorMember = null;
        string? anchorMemberQuery = afterMember ?? beforeMember;
        bool insertBeforeAnchor = beforeMember is not null || (afterMember is null && position == "before");

        TypeDeclarationSyntax? targetType;
        if (anchorMemberQuery is not null)
        {
            MemberResolutionResult anchorRes = ResolveMember(root, currentText, anchorMemberQuery, typeName, parameterTypes, overloadIndex, index, "add_member");
            if (anchorRes.Error is not null)
            {
                return SyntaxOpResult.Fail(currentText, anchorRes.Error, typeName: typeName, memberName: anchorMemberQuery);
            }

            anchorMember = anchorRes.Member!;
            targetType = anchorMember.Parent as TypeDeclarationSyntax;
            if (targetType is null)
            {
                return SyntaxOpResult.Fail(
                    currentText,
                    new CommandError("invalid_target", $"Operation {index} (add_member) anchor member '{anchorMemberQuery}' is not directly inside a type declaration."),
                    typeName: typeName,
                    memberName: anchorMemberQuery);
            }
        }
        else
        {
            TypeResolutionResult typeRes = ResolveTargetType(root, currentText, typeName, index, "add_member");
            if (typeRes.Error is not null)
            {
                return SyntaxOpResult.Fail(currentText, typeRes.Error, typeName: typeName);
            }

            targetType = typeRes.Type!;
        }

        string resolvedTypeName = GetQualifiedTypeName(targetType);
        string addedMemberName = GetMemberName(parsedMember);
        string lineEnding = snapshot.LineEnding;

        // Handle bodyless record declaration like `public record Foo(int X);`
        if (targetType.OpenBraceToken.IsKind(SyntaxKind.None) || targetType.OpenBraceToken.IsMissing)
        {
            string typeIndent = GetLineIndent(currentText, targetType.SpanStart);
            string indentUnit = typeIndent.Contains('\t') ? "\t" : "    ";
            string memberIndent = typeIndent + indentUnit;
            string indented = ReindentText(rawDeclaration, memberIndent, lineEnding);

            if (!targetType.SemicolonToken.IsKind(SyntaxKind.None) && !targetType.SemicolonToken.IsMissing)
            {
                string replacement = $"{lineEnding}{typeIndent}{{{lineEnding}{indented}{lineEnding}{typeIndent}}}";
                SourceText afterRecord = currentText.WithChanges(new TextChange(targetType.SemicolonToken.Span, replacement));
                return SyntaxOpResult.Success(afterRecord, changed: true, typeName: resolvedTypeName, memberName: addedMemberName);
            }

            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("invalid_target", $"Operation {index} (add_member) target type '{resolvedTypeName}' does not have braces or a terminating semicolon."),
                typeName: resolvedTypeName);
        }

        string computedMemberIndent = ComputeMemberIndent(currentText, targetType, anchorMember);
        string formattedMember = ReindentText(rawDeclaration, computedMemberIndent, lineEnding);

        SourceText updatedText;
        if (anchorMember is not null)
        {
            if (insertBeforeAnchor)
            {
                int insertPos = GetMemberBlockStartLineOffset(currentText, anchorMember);
                updatedText = currentText.WithChanges(new TextChange(new TextSpan(insertPos, 0), formattedMember + lineEnding + lineEnding));
            }
            else
            {
                TextLine endLine = currentText.Lines.GetLineFromPosition(anchorMember.Span.End);
                int insertPos = endLine.EndIncludingLineBreak;
                string leadingNl = endLine.End == endLine.EndIncludingLineBreak ? lineEnding : string.Empty;
                updatedText = currentText.WithChanges(new TextChange(new TextSpan(insertPos, 0), leadingNl + lineEnding + formattedMember + lineEnding));
            }
        }
        else if (position == "start")
        {
            TextLine openBraceLine = currentText.Lines.GetLineFromPosition(targetType.OpenBraceToken.Span.End);
            int insertPos = openBraceLine.EndIncludingLineBreak;
            string leadingNl = openBraceLine.End == openBraceLine.EndIncludingLineBreak ? lineEnding : string.Empty;
            string trailingNl = targetType.Members.Count > 0 ? lineEnding + lineEnding : lineEnding;
            updatedText = currentText.WithChanges(new TextChange(new TextSpan(insertPos, 0), leadingNl + formattedMember + trailingNl));
        }
        else
        {
            // Insert at end of type, just before CloseBraceToken line.
            if (targetType.Members.Count > 0)
            {
                MemberDeclarationSyntax lastMember = targetType.Members[^1];
                TextLine lastEndLine = currentText.Lines.GetLineFromPosition(lastMember.Span.End);
                int insertPos = lastEndLine.EndIncludingLineBreak;
                string leadingNl = lastEndLine.End == lastEndLine.EndIncludingLineBreak ? lineEnding : string.Empty;
                updatedText = currentText.WithChanges(new TextChange(new TextSpan(insertPos, 0), leadingNl + lineEnding + formattedMember + lineEnding));
            }
            else
            {
                TextLine closeBraceLine = currentText.Lines.GetLineFromPosition(targetType.CloseBraceToken.SpanStart);
                if (closeBraceLine.LineNumber == currentText.Lines.GetLineFromPosition(targetType.OpenBraceToken.SpanStart).LineNumber)
                {
                    // Single-line empty type: `public class Foo { }`
                    string typeIndent = GetLineIndent(currentText, targetType.SpanStart);
                    TextSpan betweenBraces = TextSpan.FromBounds(targetType.OpenBraceToken.Span.End, targetType.CloseBraceToken.SpanStart);
                    updatedText = currentText.WithChanges(new TextChange(betweenBraces, $"{lineEnding}{formattedMember}{lineEnding}{typeIndent}"));
                }
                else
                {
                    updatedText = currentText.WithChanges(new TextChange(new TextSpan(closeBraceLine.Start, 0), formattedMember + lineEnding));
                }
            }
        }

        return SyntaxOpResult.Success(updatedText, changed: true, typeName: resolvedTypeName, memberName: addedMemberName);
    }

    private static SyntaxOpResult ApplyReplaceMember(
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string memberQuery = GetOptionalString(op, "member_name", "symbol", "member")!;
        string? typeName = GetOptionalString(op, "type_name");
        string[]? parameterTypes = GetOptionalStringArray(op, "parameter_types");
        int? overloadIndex = GetOptionalInt(op, "overload_index");
        string mode = (GetOptionalString(op, "mode") ?? "member").Trim().ToLowerInvariant();
        string rawNewText = GetOptionalString(op, "new_text", "member_declaration", "new_body", "declaration", "code")!;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(currentText, path: filePath, cancellationToken: cancellationToken);
        CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(cancellationToken);

        MemberResolutionResult resolved = ResolveMember(root, currentText, memberQuery, typeName, parameterTypes, overloadIndex, index, "replace_member");
        if (resolved.Error is not null)
        {
            return SyntaxOpResult.Fail(currentText, resolved.Error, typeName: typeName, memberName: memberQuery);
        }

        MemberDeclarationSyntax targetMember = resolved.Member!;
        string resolvedTypeName = GetEnclosingTypeName(targetMember);
        string resolvedMemberName = GetMemberName(targetMember);
        string lineEnding = snapshot.LineEnding;

        if (mode == "body")
        {
            return ApplyReplaceMemberBody(targetMember, rawNewText, index, currentText, lineEnding, resolvedTypeName, resolvedMemberName);
        }

        MemberDeclarationSyntax? parsedReplacement = SyntaxFactory.ParseMemberDeclaration(rawNewText);
        if (parsedReplacement is null || parsedReplacement.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            string diagMsg = parsedReplacement is null
                ? "could not be parsed as a C# member declaration."
                : string.Join("; ", parsedReplacement.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.GetMessage()).Take(3));
            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("invalid_syntax", $"Operation {index} (replace_member) replacement is not valid C#: {diagMsg}"),
                typeName: resolvedTypeName,
                memberName: resolvedMemberName);
        }

        string memberIndent = GetLineIndent(currentText, targetMember.SpanStart);
        string formattedReplacement = ReindentText(rawNewText, memberIndent, lineEnding);

        bool replacementIncludesDocComment = rawNewText.TrimStart().StartsWith("///", StringComparison.Ordinal);
        int replaceStart;
        if (replacementIncludesDocComment)
        {
            replaceStart = GetMemberBlockStartLineOffset(currentText, targetMember);
        }
        else
        {
            TextLine startLine = currentText.Lines.GetLineFromPosition(targetMember.SpanStart);
            string beforeOnLine = currentText.ToString(TextSpan.FromBounds(startLine.Start, targetMember.SpanStart));
            if (string.IsNullOrWhiteSpace(beforeOnLine))
            {
                replaceStart = startLine.Start;
            }
            else
            {
                replaceStart = targetMember.SpanStart;
                // Strip leading memberIndent from first line only since prefix already sits before SpanStart.
                if (formattedReplacement.StartsWith(memberIndent, StringComparison.Ordinal))
                {
                    formattedReplacement = formattedReplacement[memberIndent.Length..];
                }
            }
        }

        TextSpan replaceSpan = TextSpan.FromBounds(replaceStart, targetMember.Span.End);
        SourceText after = currentText.WithChanges(new TextChange(replaceSpan, formattedReplacement));
        bool changed = !string.Equals(currentText.ToString(), after.ToString(), StringComparison.Ordinal);
        return SyntaxOpResult.Success(after, changed, typeName: resolvedTypeName, memberName: resolvedMemberName);
    }

    private static SyntaxOpResult ApplyReplaceMemberBody(
        MemberDeclarationSyntax targetMember,
        string rawNewBody,
        int index,
        SourceText currentText,
        string lineEnding,
        string resolvedTypeName,
        string resolvedMemberName)
    {
        string memberIndent = GetLineIndent(currentText, targetMember.SpanStart);
        string indentUnit = memberIndent.Contains('\t') ? "\t" : "    ";
        string trimmed = rawNewBody.Trim();

        // Determine existing body span to replace (from after parameter list/identifier through body/semicolon).
        TextSpan? existingBodySpan = targetMember switch
        {
            BaseMethodDeclarationSyntax m when m.Body is not null => m.Body.Span,
            BaseMethodDeclarationSyntax m when m.ExpressionBody is not null => TextSpan.FromBounds(
                m.ExpressionBody.SpanStart,
                m.SemicolonToken.IsMissing ? m.ExpressionBody.Span.End : m.SemicolonToken.Span.End),
            PropertyDeclarationSyntax p when p.AccessorList is not null => p.AccessorList.Span,
            PropertyDeclarationSyntax p when p.ExpressionBody is not null => TextSpan.FromBounds(
                p.ExpressionBody.SpanStart,
                p.SemicolonToken.IsMissing ? p.ExpressionBody.Span.End : p.SemicolonToken.Span.End),
            IndexerDeclarationSyntax idx when idx.AccessorList is not null => idx.AccessorList.Span,
            IndexerDeclarationSyntax idx when idx.ExpressionBody is not null => TextSpan.FromBounds(
                idx.ExpressionBody.SpanStart,
                idx.SemicolonToken.IsMissing ? idx.ExpressionBody.Span.End : idx.SemicolonToken.Span.End),
            _ => null,
        };

        if (existingBodySpan is null)
        {
            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("invalid_target", $"Operation {index} (replace_member mode=body) target member '{resolvedMemberName}' ({targetMember.Kind()}) does not have a replaceable body."),
                typeName: resolvedTypeName,
                memberName: resolvedMemberName);
        }

        bool isPropertyOrIndexer = targetMember is PropertyDeclarationSyntax or IndexerDeclarationSyntax;
        string replacementText;

        if (trimmed.StartsWith("=>", StringComparison.Ordinal))
        {
            string exprBody = trimmed.EndsWith(';') ? trimmed : trimmed + ";";
            string probe = isPropertyOrIndexer
                ? $"class __C {{ int __P {exprBody} }}"
                : $"class __C {{ void __M() {exprBody} }}";
            SyntaxTree probeTree = CSharpSyntaxTree.ParseText(probe);
            if (probeTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                return SyntaxOpResult.Fail(
                    currentText,
                    new CommandError("invalid_syntax", $"Operation {index} (replace_member mode=body) expression body is not valid C#."),
                    typeName: resolvedTypeName,
                    memberName: resolvedMemberName);
            }

            replacementText = ReindentText(exprBody, memberIndent + indentUnit, lineEnding).TrimStart();
        }
        else if (isPropertyOrIndexer)
        {
            string accessorBlock = trimmed.StartsWith('{') && trimmed.EndsWith('}')
                ? rawNewBody
                : $"{{{lineEnding}{rawNewBody}{lineEnding}}}";
            string probe = $"class __C {{ int __P {accessorBlock} }}";
            SyntaxTree probeTree = CSharpSyntaxTree.ParseText(probe);
            if (probeTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                return SyntaxOpResult.Fail(
                    currentText,
                    new CommandError("invalid_syntax", $"Operation {index} (replace_member mode=body) property/indexer accessor block is not valid C#."),
                    typeName: resolvedTypeName,
                    memberName: resolvedMemberName);
            }

            replacementText = FormatBlockForBodySpan(accessorBlock, currentText, existingBodySpan.Value, memberIndent, lineEnding);
        }
        else
        {
            string blockText;
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
            {
                blockText = rawNewBody;
            }
            else
            {
                string indentedStatements = ReindentText(rawNewBody, indentUnit, lineEnding);
                blockText = $"{{{lineEnding}{indentedStatements}{lineEnding}}}";
            }

            string probe = $"class __C {{ void __M() {blockText} }}";
            SyntaxTree probeTree = CSharpSyntaxTree.ParseText(probe);
            if (probeTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                return SyntaxOpResult.Fail(
                    currentText,
                    new CommandError("invalid_syntax", $"Operation {index} (replace_member mode=body) method body is not valid C#."),
                    typeName: resolvedTypeName,
                    memberName: resolvedMemberName);
            }

            replacementText = FormatBlockForBodySpan(blockText, currentText, existingBodySpan.Value, memberIndent, lineEnding);
        }

        // Handle clean transitions between block body and expression body.
        TextSpan replaceSpan = existingBodySpan.Value;
        bool wasExpressionBody = (targetMember is BaseMethodDeclarationSyntax bm && bm.ExpressionBody is not null)
                                 || (targetMember is PropertyDeclarationSyntax prop && prop.ExpressionBody is not null)
                                 || (targetMember is IndexerDeclarationSyntax ind && ind.ExpressionBody is not null);
        if (wasExpressionBody && !trimmed.StartsWith("=>", StringComparison.Ordinal) && replacementText.Contains('\n'))
        {
            // Trim horizontal whitespace right before `=>` so we get clean `<sig>\n<indent>{...}`
            int trimStart = replaceSpan.Start;
            while (trimStart > 0 && currentText[trimStart - 1] is ' ' or '\t')
            {
                trimStart--;
            }

            replaceSpan = TextSpan.FromBounds(trimStart, replaceSpan.End);
            replacementText = lineEnding + memberIndent + replacementText;
        }
        else if (!wasExpressionBody && trimmed.StartsWith("=>", StringComparison.Ordinal) && !replacementText.Contains('\n'))
        {
            // Trim whitespace/newlines right before `{` so block -> single-line expression body reads `<sig> => expr;`
            int trimStart = replaceSpan.Start;
            while (trimStart > 0 && currentText[trimStart - 1] is ' ' or '\t' or '\r' or '\n')
            {
                trimStart--;
            }

            replaceSpan = TextSpan.FromBounds(trimStart, replaceSpan.End);
            replacementText = " " + replacementText;
        }

        SourceText after = currentText.WithChanges(new TextChange(replaceSpan, replacementText));
        bool changed = !string.Equals(currentText.ToString(), after.ToString(), StringComparison.Ordinal);
        return SyntaxOpResult.Success(after, changed, typeName: resolvedTypeName, memberName: resolvedMemberName);
    }

    private static string FormatBlockForBodySpan(
        string blockText,
        SourceText currentText,
        TextSpan existingBodySpan,
        string memberIndent,
        string lineEnding)
    {
        string reindented = ReindentText(blockText, memberIndent, lineEnding);
        TextLine bodyStartLine = currentText.Lines.GetLineFromPosition(existingBodySpan.Start);
        string beforeBodyOnLine = currentText.ToString(TextSpan.FromBounds(bodyStartLine.Start, existingBodySpan.Start));
        // If `{` is preceded by `memberIndent` (typical Allman style) or signature (K&R style), strip the leading memberIndent on line 0.
        if (reindented.StartsWith(memberIndent, StringComparison.Ordinal))
        {
            return reindented[memberIndent.Length..];
        }

        return reindented;
    }

    private static SyntaxOpResult ApplyRemoveMember(
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string memberQuery = GetOptionalString(op, "member_name", "symbol", "member")!;
        string? typeName = GetOptionalString(op, "type_name");
        string[]? parameterTypes = GetOptionalStringArray(op, "parameter_types");
        int? overloadIndex = GetOptionalInt(op, "overload_index");

        SyntaxTree tree = CSharpSyntaxTree.ParseText(currentText, path: filePath, cancellationToken: cancellationToken);
        CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(cancellationToken);

        MemberResolutionResult resolved = ResolveMember(root, currentText, memberQuery, typeName, parameterTypes, overloadIndex, index, "remove_member");
        if (resolved.Error is not null)
        {
            return SyntaxOpResult.Fail(currentText, resolved.Error, typeName: typeName, memberName: memberQuery);
        }

        MemberDeclarationSyntax targetMember = resolved.Member!;
        string resolvedTypeName = GetEnclosingTypeName(targetMember);
        string resolvedMemberName = GetMemberName(targetMember);

        int removeStart = GetMemberBlockStartLineOffset(currentText, targetMember);
        TextLine endLine = currentText.Lines.GetLineFromPosition(targetMember.Span.End);
        int removeEnd = endLine.EndIncludingLineBreak;

        // Consume at most one trailing blank line so removing a member doesn't leave double blank lines.
        if (endLine.LineNumber + 1 < currentText.Lines.Count)
        {
            TextLine nextLine = currentText.Lines[endLine.LineNumber + 1];
            if (string.IsNullOrWhiteSpace(nextLine.ToString()))
            {
                removeEnd = nextLine.EndIncludingLineBreak;
            }
        }

        SourceText after = currentText.WithChanges(new TextChange(TextSpan.FromBounds(removeStart, removeEnd), string.Empty));
        return SyntaxOpResult.Success(after, changed: true, typeName: resolvedTypeName, memberName: resolvedMemberName);
    }

    private static SyntaxOpResult ApplyReplaceInMember(
        JsonElement op,
        int index,
        string filePath,
        SourceText currentText,
        FileTextSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string memberQuery = GetOptionalString(op, "member_name", "symbol", "member")!;
        string? typeName = GetOptionalString(op, "type_name");
        string[]? parameterTypes = GetOptionalStringArray(op, "parameter_types");
        int? overloadIndex = GetOptionalInt(op, "overload_index");
        string mode = (GetOptionalString(op, "mode") ?? "member").Trim().ToLowerInvariant();
        TryGetRawString(op, "old_text", out string oldText);
        if (string.IsNullOrEmpty(oldText))
        {
            TryGetRawString(op, "old", out oldText);
        }

        if (!TryGetRawString(op, "new_text", out string rawNewText))
        {
            TryGetRawString(op, "new", out rawNewText);
        }
        string newText = NormalizeTextForFile(snapshot, rawNewText);
        bool replaceAll = InputParsing.GetOptionalBool(op, "replace_all", defaultValue: false);

        SyntaxTree tree = CSharpSyntaxTree.ParseText(currentText, path: filePath, cancellationToken: cancellationToken);
        CompilationUnitSyntax root = (CompilationUnitSyntax)tree.GetRoot(cancellationToken);

        MemberResolutionResult resolved = ResolveMember(root, currentText, memberQuery, typeName, parameterTypes, overloadIndex, index, "replace_in_member");
        if (resolved.Error is not null)
        {
            return SyntaxOpResult.Fail(currentText, resolved.Error, typeName: typeName, memberName: memberQuery);
        }

        MemberDeclarationSyntax targetMember = resolved.Member!;
        string resolvedTypeName = GetEnclosingTypeName(targetMember);
        string resolvedMemberName = GetMemberName(targetMember);

        TextSpan scopeSpan = ResolveMemberTargetSpan(targetMember, mode);
        string scopeText = currentText.ToString(scopeSpan);

        string effectiveOldText = oldText;
        int matchCount = CountOccurrences(scopeText, effectiveOldText);
        if (matchCount == 0)
        {
            string normalizedOldText = NormalizeTextForFile(snapshot, oldText);
            if (!string.Equals(normalizedOldText, oldText, StringComparison.Ordinal))
            {
                int normalizedCount = CountOccurrences(scopeText, normalizedOldText);
                if (normalizedCount > 0)
                {
                    effectiveOldText = normalizedOldText;
                    matchCount = normalizedCount;
                }
            }
        }

        if (matchCount == 0)
        {
            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("old_text_not_found", $"Operation {index} (replace_in_member) old_text was not found inside member '{resolvedMemberName}'."),
                typeName: resolvedTypeName,
                memberName: resolvedMemberName,
                matchCount: 0);
        }

        if (!replaceAll && matchCount > 1)
        {
            return SyntaxOpResult.Fail(
                currentText,
                new CommandError("old_text_ambiguous", $"Operation {index} (replace_in_member) old_text matched {matchCount} times inside member '{resolvedMemberName}'. Make old_text more specific or set replace_all=true."),
                typeName: resolvedTypeName,
                memberName: resolvedMemberName,
                matchCount: matchCount);
        }

        string updatedScopeText = replaceAll
            ? scopeText.Replace(effectiveOldText, newText, StringComparison.Ordinal)
            : ReplaceFirst(scopeText, effectiveOldText, newText);

        SourceText after = currentText.WithChanges(new TextChange(scopeSpan, updatedScopeText));
        bool changed = !string.Equals(scopeText, updatedScopeText, StringComparison.Ordinal);
        return SyntaxOpResult.Success(after, changed, typeName: resolvedTypeName, memberName: resolvedMemberName, matchCount: matchCount);
    }

    private static TypeResolutionResult ResolveTargetType(
        CompilationUnitSyntax root,
        SourceText currentText,
        string? typeName,
        int index,
        string operationKind)
    {
        List<TypeDeclarationSyntax> allTypes = root.DescendantNodes().OfType<TypeDeclarationSyntax>().ToList();
        if (allTypes.Count == 0)
        {
            return new TypeResolutionResult(
                null,
                new CommandError("target_type_not_found", $"Operation {index} ({operationKind}) could not find any type declaration in the file."));
        }

        if (string.IsNullOrWhiteSpace(typeName))
        {
            return new TypeResolutionResult(allTypes[0], null);
        }

        string trimmed = typeName.Trim();
        List<TypeDeclarationSyntax> matches = allTypes
            .Where(t => MatchesTypeName(t, trimmed))
            .ToList();

        if (matches.Count == 0)
        {
            string available = string.Join(", ", allTypes.Select(GetQualifiedTypeName).Take(10));
            return new TypeResolutionResult(
                null,
                new CommandError("target_type_not_found", $"Operation {index} ({operationKind}) could not find type '{trimmed}'. Available types: {available}"));
        }

        if (matches.Count > 1)
        {
            string locations = string.Join(", ", matches.Take(10).Select(t =>
                $"{GetQualifiedTypeName(t)}@{currentText.Lines.GetLinePosition(t.SpanStart).Line + 1}"));
            return new TypeResolutionResult(
                null,
                new CommandError("type_name_ambiguous", $"Operation {index} ({operationKind}) type_name '{trimmed}' matched {matches.Count} types: {locations}"));
        }

        return new TypeResolutionResult(matches[0], null);
    }

    private static MemberResolutionResult ResolveMember(
        CompilationUnitSyntax root,
        SourceText currentText,
        string memberQuery,
        string? explicitTypeName,
        string[]? parameterTypes,
        int? overloadIndex,
        int index,
        string operationKind)
    {
        string? effectiveTypeName = explicitTypeName?.Trim();
        string simpleMemberName = memberQuery.Trim();

        // Allow qualified "TypeName.MemberName" or "Outer.Inner.MemberName" syntax (except ".ctor").
        if (!string.Equals(simpleMemberName, ".ctor", StringComparison.OrdinalIgnoreCase) &&
            simpleMemberName.Contains('.', StringComparison.Ordinal))
        {
            int lastDot = simpleMemberName.LastIndexOf('.');
            string prefix = simpleMemberName[..lastDot].Trim();
            string suffix = simpleMemberName[(lastDot + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(prefix) && !string.IsNullOrWhiteSpace(suffix))
            {
                if (string.IsNullOrWhiteSpace(effectiveTypeName))
                {
                    effectiveTypeName = prefix;
                }

                simpleMemberName = suffix;
            }
        }

        List<MemberDeclarationSyntax> allMembers = root.DescendantNodes()
            .OfType<MemberDeclarationSyntax>()
            .Where(m => m is not BaseNamespaceDeclarationSyntax)
            .ToList();

        List<MemberDeclarationSyntax> candidates = allMembers
            .Where(m => MemberMatchesName(m, simpleMemberName) &&
                        (string.IsNullOrWhiteSpace(effectiveTypeName) || MatchesEnclosingType(m, effectiveTypeName)))
            .ToList();

        if (candidates.Count == 0)
        {
            IEnumerable<MemberDeclarationSyntax> scopeMembers = string.IsNullOrWhiteSpace(effectiveTypeName)
                ? allMembers
                : allMembers.Where(m => MatchesEnclosingType(m, effectiveTypeName));
            string available = string.Join(", ", scopeMembers.Select(GetMemberName).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).Take(12));
            string scopeSuffix = string.IsNullOrWhiteSpace(effectiveTypeName) ? string.Empty : $" in type '{effectiveTypeName}'";
            string hint = string.IsNullOrEmpty(available) ? string.Empty : $" Available members: {available}";
            return new MemberResolutionResult(
                null,
                new CommandError("member_not_found", $"Operation {index} ({operationKind}) could not find member '{simpleMemberName}'{scopeSuffix}.{hint}"));
        }

        if (parameterTypes is not null)
        {
            List<MemberDeclarationSyntax> byParams = candidates
                .Where(m => ParameterTypesMatch(m, parameterTypes))
                .ToList();
            if (byParams.Count == 0)
            {
                string sigs = FormatCandidateSignatures(candidates, currentText);
                return new MemberResolutionResult(
                    null,
                    new CommandError("member_not_found", $"Operation {index} ({operationKind}) no overload of '{simpleMemberName}' matched parameter_types [{string.Join(", ", parameterTypes)}]. Candidates: {sigs}"));
            }

            candidates = byParams;
        }

        if (overloadIndex.HasValue)
        {
            if (overloadIndex.Value < 0 || overloadIndex.Value >= candidates.Count)
            {
                string sigs = FormatCandidateSignatures(candidates, currentText);
                return new MemberResolutionResult(
                    null,
                    new CommandError("invalid_input", $"Operation {index} ({operationKind}) overload_index={overloadIndex.Value} is out of range (0..{candidates.Count - 1}). Candidates: {sigs}"));
            }

            return new MemberResolutionResult(candidates[overloadIndex.Value], null);
        }

        if (candidates.Count > 1)
        {
            string sigs = FormatCandidateSignatures(candidates, currentText);
            return new MemberResolutionResult(
                null,
                new CommandError("member_name_ambiguous", $"Operation {index} ({operationKind}) member '{memberQuery}' matched {candidates.Count} members. Disambiguate with type_name, parameter_types, or overload_index. Candidates: {sigs}"));
        }

        return new MemberResolutionResult(candidates[0], null);
    }

    private static string FormatCandidateSignatures(IReadOnlyList<MemberDeclarationSyntax> candidates, SourceText text)
        => string.Join("; ", candidates.Take(10).Select((m, idx) =>
        {
            int line = text.Lines.GetLinePosition(m.SpanStart).Line + 1;
            string enclosing = GetEnclosingTypeName(m);
            string ownerPrefix = string.IsNullOrEmpty(enclosing) ? string.Empty : enclosing + ".";
            string paramText = GetParameterListText(m);
            return $"[{idx}] {ownerPrefix}{GetMemberName(m)}{paramText}@{line}";
        }));

    private static string GetParameterListText(MemberDeclarationSyntax member)
    {
        ParameterListSyntax? list = member switch
        {
            BaseMethodDeclarationSyntax m => m.ParameterList,
            DelegateDeclarationSyntax d => d.ParameterList,
            _ => null,
        };
        if (list is not null)
        {
            return "(" + string.Join(", ", list.Parameters.Select(p => NormalizeTypeName(p.Type?.ToString() ?? string.Empty))) + ")";
        }

        if (member is IndexerDeclarationSyntax idx)
        {
            return "[" + string.Join(", ", idx.ParameterList.Parameters.Select(p => NormalizeTypeName(p.Type?.ToString() ?? string.Empty))) + "]";
        }

        return string.Empty;
    }

    private static bool ParameterTypesMatch(MemberDeclarationSyntax member, string[] expectedTypes)
    {
        SeparatedSyntaxList<ParameterSyntax>? parameters = member switch
        {
            BaseMethodDeclarationSyntax m => m.ParameterList.Parameters,
            IndexerDeclarationSyntax idx => idx.ParameterList.Parameters,
            DelegateDeclarationSyntax d => d.ParameterList.Parameters,
            _ => null,
        };

        if (parameters is null || parameters.Value.Count != expectedTypes.Length)
        {
            return false;
        }

        for (int i = 0; i < expectedTypes.Length; i++)
        {
            string actual = NormalizeTypeName(parameters.Value[i].Type?.ToString() ?? string.Empty);
            string expected = NormalizeTypeName(expectedTypes[i]);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeTypeName(string raw)
        => string.Concat(raw.Where(c => !char.IsWhiteSpace(c)));

    private static bool MemberMatchesName(MemberDeclarationSyntax member, string targetName)
    {
        if (member is BaseFieldDeclarationSyntax field)
        {
            return field.Declaration.Variables.Any(v =>
                string.Equals(v.Identifier.ValueText, targetName, StringComparison.Ordinal));
        }

        if (member is ConstructorDeclarationSyntax ctor &&
            (string.Equals(targetName, ".ctor", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(ctor.Identifier.ValueText, targetName, StringComparison.Ordinal)))
        {
            return true;
        }

        if (member is IndexerDeclarationSyntax &&
            (string.Equals(targetName, "this", StringComparison.Ordinal) ||
             string.Equals(targetName, "this[]", StringComparison.Ordinal)))
        {
            return true;
        }

        return string.Equals(GetMemberName(member), targetName, StringComparison.Ordinal);
    }

    private static string GetMemberName(MemberDeclarationSyntax member)
        => member switch
        {
            MethodDeclarationSyntax m => m.Identifier.ValueText,
            ConstructorDeclarationSyntax c => c.Identifier.ValueText,
            DestructorDeclarationSyntax d => "~" + d.Identifier.ValueText,
            PropertyDeclarationSyntax p => p.Identifier.ValueText,
            IndexerDeclarationSyntax => "this",
            EventDeclarationSyntax e => e.Identifier.ValueText,
            BaseFieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText ?? string.Empty,
            DelegateDeclarationSyntax d => d.Identifier.ValueText,
            BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
            OperatorDeclarationSyntax op => "operator " + op.OperatorToken.ValueText,
            ConversionOperatorDeclarationSyntax conv => $"{conv.ImplicitOrExplicitKeyword.ValueText} operator {conv.Type}",
            _ => string.Empty,
        };

    private static bool MatchesEnclosingType(MemberDeclarationSyntax member, string typeName)
    {
        TypeDeclarationSyntax? enclosing = member.Parent as TypeDeclarationSyntax;
        if (enclosing is null)
        {
            return false;
        }

        return MatchesTypeName(enclosing, typeName);
    }

    private static bool MatchesTypeName(TypeDeclarationSyntax type, string targetTypeName)
    {
        if (string.Equals(type.Identifier.ValueText, targetTypeName, StringComparison.Ordinal))
        {
            return true;
        }

        string qualified = GetQualifiedTypeName(type);
        if (string.Equals(qualified, targetTypeName, StringComparison.Ordinal))
        {
            return true;
        }

        return qualified.EndsWith("." + targetTypeName, StringComparison.Ordinal);
    }

    private static string GetQualifiedTypeName(BaseTypeDeclarationSyntax type)
    {
        List<string> parts = new();
        SyntaxNode? current = type;
        while (current is BaseTypeDeclarationSyntax bt)
        {
            parts.Add(bt.Identifier.ValueText);
            current = current.Parent;
        }

        parts.Reverse();
        return string.Join(".", parts);
    }

    private static string GetEnclosingTypeName(MemberDeclarationSyntax member)
        => member.Parent is BaseTypeDeclarationSyntax bt ? GetQualifiedTypeName(bt) : string.Empty;

    private static TextSpan ResolveMemberTargetSpan(MemberDeclarationSyntax member, string mode)
    {
        if (!string.Equals(mode, "body", StringComparison.OrdinalIgnoreCase))
        {
            return member.Span;
        }

        return member switch
        {
            BaseMethodDeclarationSyntax m when m.Body is not null => m.Body.Span,
            BaseMethodDeclarationSyntax m when m.ExpressionBody is not null => m.ExpressionBody.Expression.Span,
            PropertyDeclarationSyntax p when p.AccessorList is not null => p.AccessorList.Span,
            PropertyDeclarationSyntax p when p.ExpressionBody is not null => p.ExpressionBody.Expression.Span,
            IndexerDeclarationSyntax idx when idx.AccessorList is not null => idx.AccessorList.Span,
            IndexerDeclarationSyntax idx when idx.ExpressionBody is not null => idx.ExpressionBody.Expression.Span,
            EventDeclarationSyntax ev when ev.AccessorList is not null => ev.AccessorList.Span,
            _ => member.Span,
        };
    }

    private static int GetMemberBlockStartLineOffset(SourceText text, MemberDeclarationSyntax member)
    {
        TextLine memberLine = text.Lines.GetLineFromPosition(member.SpanStart);
        int startLineIndex = memberLine.LineNumber;

        // Walk backward over immediately attached doc/comment lines (stopping at blank lines or other tokens).
        while (startLineIndex > 0)
        {
            TextLine prevLine = text.Lines[startLineIndex - 1];
            string trimmedPrev = prevLine.ToString().Trim();
            if (trimmedPrev.StartsWith("///", StringComparison.Ordinal) ||
                trimmedPrev.StartsWith("//", StringComparison.Ordinal))
            {
                // Only include trivia that actually belongs to this member's leading trivia span.
                if (prevLine.Start >= member.FullSpan.Start)
                {
                    startLineIndex--;
                    continue;
                }
            }

            break;
        }

        return text.Lines[startLineIndex].Start;
    }

    private static string ComputeMemberIndent(SourceText text, TypeDeclarationSyntax targetType, MemberDeclarationSyntax? anchorMember)
    {
        if (anchorMember is not null)
        {
            return GetLineIndent(text, anchorMember.SpanStart);
        }

        if (targetType.Members.Count > 0)
        {
            return GetLineIndent(text, targetType.Members[^1].SpanStart);
        }

        string typeIndent = GetLineIndent(text, targetType.SpanStart);
        string indentUnit = typeIndent.Contains('\t') ? "\t" : "    ";
        return typeIndent + indentUnit;
    }

    private static string GetLineIndent(SourceText text, int position)
    {
        TextLine line = text.Lines.GetLineFromPosition(position);
        string lineText = line.ToString();
        int i = 0;
        while (i < lineText.Length && lineText[i] is ' ' or '\t')
        {
            i++;
        }

        return lineText[..i];
    }

    private static string ReindentText(string raw, string targetIndent, string lineEnding)
    {
        string normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] rawLines = normalized.Split('\n');

        int firstNonEmpty = 0;
        while (firstNonEmpty < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[firstNonEmpty]))
        {
            firstNonEmpty++;
        }

        int lastNonEmpty = rawLines.Length - 1;
        while (lastNonEmpty >= firstNonEmpty && string.IsNullOrWhiteSpace(rawLines[lastNonEmpty]))
        {
            lastNonEmpty--;
        }

        if (firstNonEmpty > lastNonEmpty)
        {
            return string.Empty;
        }

        string[] slice = rawLines[firstNonEmpty..(lastNonEmpty + 1)];

        // Find minimum common leading indent across non-empty lines.
        int minIndent = int.MaxValue;
        foreach (string line in slice)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int indentLen = 0;
            while (indentLen < line.Length && line[indentLen] is ' ' or '\t')
            {
                indentLen++;
            }

            if (indentLen < minIndent)
            {
                minIndent = indentLen;
            }
        }

        if (minIndent == int.MaxValue)
        {
            minIndent = 0;
        }

        StringBuilder sb = new();
        for (int i = 0; i < slice.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(lineEnding);
            }

            string line = slice[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            sb.Append(targetIndent);
            sb.Append(line.AsSpan(Math.Min(minIndent, line.Length)).TrimEnd());
        }

        return sb.ToString();
    }

    private static bool TryBuildUsingDirective(
        string raw,
        bool isGlobal,
        bool isStatic,
        string? alias,
        out string directiveLine,
        out UsingSpec spec,
        out string? error)
    {
        directiveLine = string.Empty;
        spec = default;
        error = null;

        string text = raw.Trim();
        if (text.EndsWith(';'))
        {
            text = text[..^1].Trim();
        }

        if (text.StartsWith("global ", StringComparison.Ordinal))
        {
            isGlobal = true;
            text = text["global ".Length..].Trim();
        }

        if (text.StartsWith("using ", StringComparison.Ordinal))
        {
            text = text["using ".Length..].Trim();
        }

        if (text.StartsWith("static ", StringComparison.Ordinal))
        {
            isStatic = true;
            text = text["static ".Length..].Trim();
        }

        string? resolvedAlias = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim();
        int eqIdx = text.IndexOf('=');
        if (eqIdx >= 0)
        {
            string left = text[..eqIdx].Trim();
            string right = text[(eqIdx + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(resolvedAlias))
            {
                resolvedAlias = left;
            }

            text = right;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "namespace or type target is empty.";
            return false;
        }

        StringBuilder sb = new();
        if (isGlobal)
        {
            sb.Append("global ");
        }

        sb.Append("using ");
        if (isStatic)
        {
            sb.Append("static ");
        }

        if (!string.IsNullOrWhiteSpace(resolvedAlias))
        {
            sb.Append(resolvedAlias);
            sb.Append(" = ");
        }

        sb.Append(text);
        sb.Append(';');
        directiveLine = sb.ToString();

        SyntaxTree probe = CSharpSyntaxTree.ParseText(directiveLine + "\n");
        CompilationUnitSyntax probeRoot = (CompilationUnitSyntax)probe.GetRoot();
        Diagnostic? firstErr = probe.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (firstErr is not null || probeRoot.Usings.Count != 1)
        {
            error = firstErr?.GetMessage() ?? "not a valid C# using directive.";
            return false;
        }

        UsingDirectiveSyntax parsed = probeRoot.Usings[0];
        spec = new UsingSpec(
            IsGlobal: isGlobal,
            IsStatic: isStatic,
            Alias: resolvedAlias,
            TargetName: parsed.NamespaceOrType.ToString().Trim(),
            NormalizedDirective: NormalizeUsingDirective(parsed));
        return true;
    }

    private static bool IsGlobalUsing(UsingDirectiveSyntax u)
        => u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);

    private static string NormalizeUsingDirective(UsingDirectiveSyntax u)
    {
        StringBuilder sb = new();
        if (IsGlobalUsing(u))
        {
            sb.Append("global ");
        }

        sb.Append("using ");
        if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
        {
            sb.Append("static ");
        }

        if (u.Alias is not null)
        {
            sb.Append(u.Alias.Name.Identifier.ValueText);
            sb.Append(" = ");
        }

        sb.Append(u.NamespaceOrType.ToString().Trim());
        sb.Append(';');
        return sb.ToString();
    }

    private static string GetUsingSortKey(UsingDirectiveSyntax u)
        => u.NamespaceOrType.ToString().Trim();

    private static string GetUsingSortKey(UsingSpec spec)
        => spec.TargetName;

    private static SourceText InsertLineAfterNode(SourceText text, SyntaxNode node, string lineContent, string lineEnding)
    {
        TextLine endLine = text.Lines.GetLineFromPosition(node.Span.End);
        int insertPos = endLine.EndIncludingLineBreak;
        string prefix = endLine.End == endLine.EndIncludingLineBreak ? lineEnding : string.Empty;
        return text.WithChanges(new TextChange(new TextSpan(insertPos, 0), prefix + lineContent + lineEnding));
    }

    private static int FindTopOfFileUsingInsertionOffset(SourceText text, CompilationUnitSyntax root)
    {
        SyntaxToken firstToken = root.GetFirstToken();
        int offset = 0;
        foreach (SyntaxTrivia trivia in firstToken.LeadingTrivia)
        {
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                trivia.IsDirective)
            {
                TextLine triviaEndLine = text.Lines.GetLineFromPosition(trivia.Span.End);
                offset = triviaEndLine.EndIncludingLineBreak;
            }
        }

        return offset;
    }

    private static bool StartsWithBlankLine(SourceText text, int offset)
    {
        if (offset >= text.Length)
        {
            return false;
        }

        TextLine line = text.Lines.GetLineFromPosition(offset);
        return string.IsNullOrWhiteSpace(line.ToString());
    }

    private static void ValidateOptionalStringProp(JsonElement op, string name, int index, List<CommandError> errors)
    {
        if (op.TryGetProperty(name, out JsonElement prop) &&
            prop.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined))
        {
            errors.Add(new CommandError("invalid_input", $"Operation at index {index} property '{name}' must be a string."));
        }
    }

    private static void ValidateOptionalStringArrayProp(JsonElement op, string name, int index, List<CommandError> errors)
    {
        if (!op.TryGetProperty(name, out JsonElement prop) || prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }

        if (prop.ValueKind != JsonValueKind.Array || prop.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
        {
            errors.Add(new CommandError("invalid_input", $"Operation at index {index} property '{name}' must be an array of strings."));
        }
    }

    private static void ValidateOptionalMode(JsonElement op, int index, List<CommandError> errors)
    {
        if (GetOptionalString(op, "mode") is { } mode &&
            !mode.Equals("member", StringComparison.OrdinalIgnoreCase) &&
            !mode.Equals("body", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new CommandError("invalid_input", $"Operation at index {index} property 'mode' must be 'member' or 'body'."));
        }
    }

    private static string? GetOptionalString(JsonElement op, params string[] names)
    {
        foreach (string name in names)
        {
            if (op.TryGetProperty(name, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(prop.GetString()))
            {
                return prop.GetString();
            }
        }

        return null;
    }

    private static bool TryGetRawString(JsonElement op, string name, out string value)
    {
        value = string.Empty;
        if (!op.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = prop.GetString() ?? string.Empty;
        return true;
    }

    private static string[]? GetOptionalStringArray(JsonElement op, string name)
    {
        if (!op.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return prop.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString() ?? string.Empty)
            .ToArray();
    }

    private static int? GetOptionalInt(JsonElement op, string name)
    {
        if (op.TryGetProperty(name, out JsonElement prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string NormalizeTextForFile(FileTextSnapshot snapshot, string text)
        => !snapshot.HasCrLf && !snapshot.HasBareLf
            ? text
            : EditFileText.NormalizeLineEndings(text, snapshot.LineEnding);

    private static int CountOccurrences(string text, string search)
    {
        int count = 0;
        int idx = 0;
        while ((idx = text.IndexOf(search, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += search.Length;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string oldText, string newText)
    {
        int idx = text.IndexOf(oldText, StringComparison.Ordinal);
        return idx < 0
            ? text
            : string.Concat(text.AsSpan(0, idx), newText, text.AsSpan(idx + oldText.Length));
    }

    private readonly record struct UsingSpec(
        bool IsGlobal,
        bool IsStatic,
        string? Alias,
        string TargetName,
        string NormalizedDirective);

    private sealed record TypeResolutionResult(TypeDeclarationSyntax? Type, CommandError? Error);

    private sealed record MemberResolutionResult(MemberDeclarationSyntax? Member, CommandError? Error);
}

internal sealed record SyntaxOpResult(
    SourceText UpdatedText,
    bool Changed,
    CommandError? Error,
    string? TypeName = null,
    string? MemberName = null,
    string? TargetNamespace = null,
    int? MatchCount = null)
{
    public static SyntaxOpResult Success(
        SourceText updatedText,
        bool changed,
        string? typeName = null,
        string? memberName = null,
        string? targetNamespace = null,
        int? matchCount = null)
        => new(updatedText, changed, null, typeName, memberName, targetNamespace, matchCount);

    public static SyntaxOpResult Fail(
        SourceText currentText,
        CommandError error,
        string? typeName = null,
        string? memberName = null,
        string? targetNamespace = null,
        int? matchCount = null)
        => new(currentText, false, error, typeName, memberName, targetNamespace, matchCount);
}
