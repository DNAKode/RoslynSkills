using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Options;
using Microsoft.CodeAnalysis.Text;
using RoslynSkills.Contracts;
using System.Text.Json;

namespace RoslynSkills.Core.Commands;

public sealed class FormatDocumentCommand : IAgentCommand
{
    private const int DefaultMaxFiles = 200;
    private const int MaxAllowedFiles = 2_000;

    public CommandDescriptor Descriptor { get; } = new(
        Id: "edit.format_document",
        Summary: "Format C# file(s), directory, or a targeted line/member span using Roslyn Formatter (.editorconfig-aware) on the hot workspace, with optional check-only dry-run and using sorting.",
        InputSchemaVersion: "1.0",
        OutputSchemaVersion: "1.0",
        MutatesState: true,
        RunsOnHotWorkspace: true);

    public IReadOnlyList<CommandError> Validate(JsonElement input)
    {
        List<CommandError> errors = new();
        string? filePath = GetOptionalString(input, "file_path");
        string? directoryPath = GetOptionalString(input, "directory_path");
        bool hasFilePaths = input.TryGetProperty("file_paths", out JsonElement fpProp) && fpProp.ValueKind == JsonValueKind.Array;

        if (string.IsNullOrWhiteSpace(filePath) && string.IsNullOrWhiteSpace(directoryPath) && !hasFilePaths)
        {
            errors.Add(new CommandError(
                "invalid_input",
                "Provide at least one target: 'file_path', 'file_paths', or 'directory_path'."));
            return errors;
        }

        if (!string.IsNullOrWhiteSpace(filePath) && !File.Exists(filePath))
        {
            errors.Add(new CommandError("file_not_found", $"Input file '{filePath}' does not exist."));
        }

        if (!string.IsNullOrWhiteSpace(directoryPath) && !Directory.Exists(directoryPath))
        {
            errors.Add(new CommandError("directory_not_found", $"Directory '{directoryPath}' does not exist."));
        }

        if (hasFilePaths)
        {
            if (fpProp.GetArrayLength() == 0)
            {
                errors.Add(new CommandError("invalid_input", "Property 'file_paths' must contain at least one path."));
            }
            else
            {
                foreach (JsonElement item in fpProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        errors.Add(new CommandError("invalid_input", "Every entry in 'file_paths' must be a non-empty string."));
                        break;
                    }

                    string candidate = item.GetString()!.Trim();
                    if (!File.Exists(candidate))
                    {
                        errors.Add(new CommandError("file_not_found", $"Input file '{candidate}' does not exist."));
                    }
                }
            }
        }

        int? startLine = GetOptionalPositiveInt(input, "start_line", errors);
        int? endLine = GetOptionalPositiveInt(input, "end_line", errors);
        if (startLine is not null && endLine is not null && endLine.Value < startLine.Value)
        {
            errors.Add(new CommandError("invalid_input", "'end_line' must be greater than or equal to 'start_line'."));
        }

        InputParsing.ValidateOptionalBool(input, "apply", errors);
        InputParsing.ValidateOptionalBool(input, "organize_usings", errors);
        InputParsing.ValidateOptionalInt(input, "max_files", errors, minValue: 1, maxValue: MaxAllowedFiles);
        WorkspaceInput.ValidateOptionalWorkspacePath(input, errors);
        WorkspaceInput.ValidateOptionalWorkspaceHandle(input, errors);
        InputParsing.ValidateOptionalBool(input, "require_workspace", errors);
        return errors;
    }

    public async Task<CommandExecutionResult> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        List<CommandError> validationErrors = Validate(input).ToList();
        if (validationErrors.Count > 0)
        {
            return new CommandExecutionResult(null, validationErrors);
        }

        string? filePath = GetOptionalString(input, "file_path");
        string? directoryPath = GetOptionalString(input, "directory_path");
        string? memberName = GetOptionalString(input, "member_name");
        int? startLine = GetOptionalPositiveInt(input, "start_line", errors: null);
        int? endLine = GetOptionalPositiveInt(input, "end_line", errors: null);
        bool apply = InputParsing.GetOptionalBool(input, "apply", defaultValue: true);
        bool organizeUsings = InputParsing.GetOptionalBool(input, "organize_usings", defaultValue: false);
        int maxFiles = InputParsing.GetOptionalInt(input, "max_files", defaultValue: DefaultMaxFiles, minValue: 1, maxValue: MaxAllowedFiles);
        string? workspacePath = WorkspaceInput.GetOptionalWorkspacePath(input);
        string? workspaceHandle = WorkspaceInput.GetOptionalWorkspaceHandle(input);
        bool requireWorkspace = InputParsing.GetOptionalBool(input, "require_workspace", defaultValue: false);

        List<string> targetPaths = CollectTargetFiles(input, filePath, directoryPath, maxFiles, out bool truncated);
        if (targetPaths.Count == 0)
        {
            return new CommandExecutionResult(
                new
                {
                    apply_changes = apply,
                    organize_usings = organizeUsings,
                    total_files = 0,
                    changed_file_count = 0,
                    wrote_file_count = 0,
                    truncated,
                    files = Array.Empty<object>(),
                },
                Array.Empty<CommandError>());
        }

        bool isSingleFileScoped = targetPaths.Count == 1 &&
                                  (startLine.HasValue || endLine.HasValue || !string.IsNullOrWhiteSpace(memberName));

        List<AtomicFileWrite> pendingWrites = new();
        List<FormattedFileResult> results = new(targetPaths.Count);
        WorkspaceContextInfo? workspaceContext = null;

        foreach (string path in targetPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CommandFileAnalysis analysis = await CommandFileAnalysis.LoadAsync(
                    path,
                    cancellationToken,
                    workspacePath,
                    workspaceHandle)
                .ConfigureAwait(false);
            workspaceContext ??= analysis.WorkspaceContext;

            CommandExecutionResult? workspaceError = WorkspaceGuard.RequireWorkspaceIfRequested(Descriptor.Id, requireWorkspace, analysis);
            if (workspaceError is not null)
            {
                return workspaceError;
            }

            if (!string.Equals(analysis.Language, LanguageNames.CSharp, StringComparison.Ordinal))
            {
                continue;
            }

            FileTextSnapshot snapshot = await EditFileText.ReadAsync(path, cancellationToken).ConfigureAwait(false);
            TextSpan? explicitSpan = null;
            if (isSingleFileScoped)
            {
                (TextSpan? resolvedSpan, CommandError? spanError) = ResolveFormatSpan(analysis, memberName, startLine, endLine);
                if (spanError is not null)
                {
                    return new CommandExecutionResult(null, new[] { spanError });
                }

                explicitSpan = resolvedSpan;
            }

            string formattedText = await FormatDocumentTextAsync(
                    analysis,
                    snapshot.Text,
                    snapshot.LineEnding,
                    explicitSpan,
                    organizeUsings,
                    cancellationToken)
                .ConfigureAwait(false);

            string preservedText = EditFileText.PreserveLineEndings(snapshot, formattedText);
            bool changed = !string.Equals(snapshot.Text, preservedText, StringComparison.Ordinal);
            int[] changedLines = changed
                ? SolutionEditSupport.ComputeChangedLines(
                    SourceText.From(snapshot.Text, snapshot.Encoding),
                    SourceText.From(preservedText, snapshot.Encoding))
                : Array.Empty<int>();

            results.Add(new FormattedFileResult(
                FilePath: path,
                Snapshot: snapshot,
                UpdatedText: preservedText,
                Changed: changed,
                ChangedLines: changedLines));

            if (apply && changed)
            {
                pendingWrites.Add(new AtomicFileWrite(
                    FilePath: path,
                    UpdatedText: preservedText,
                    Encoding: snapshot.Encoding,
                    OriginalBytes: snapshot.OriginalBytes,
                    ExpectedOriginalSha256: snapshot.ContentSha256));
            }
        }

        List<string> writtenPaths = new();
        CommandError? writeError = null;
        if (apply && pendingWrites.Count > 0)
        {
            AtomicBatchWriteResult commitResult = await EditFileText
                .WriteAtomicBatchAsync(pendingWrites, cancellationToken)
                .ConfigureAwait(false);
            if (!commitResult.Succeeded)
            {
                writeError = new CommandError(
                    commitResult.ErrorCode ?? "format_write_failed",
                    commitResult.ErrorMessage ?? "Atomic write failed while committing formatted files.");
            }
            else
            {
                writtenPaths.AddRange(commitResult.WrittenPaths);
            }
        }

        object hotWorkspaceRefresh = await HotWorkspaceEditRefresh.RefreshAfterWriteAsync(
                writtenPaths,
                wroteFile: writtenPaths.Count > 0,
                allowAddDocuments: false,
                cancellationToken)
            .ConfigureAwait(false);

        HashSet<string> writtenSet = new(writtenPaths, StringComparer.OrdinalIgnoreCase);
        object[] filePayloads = results.Select(r => new
        {
            file_path = r.FilePath,
            changed = r.Changed,
            wrote_file = writtenSet.Contains(r.FilePath),
            changed_line_count = r.ChangedLines.Length,
            changed_lines = r.ChangedLines,
            original_sha256 = r.Snapshot.ContentSha256,
            current_sha256 = r.Changed
                ? EditFileText.ComputeEncodedSha256(r.UpdatedText, r.Snapshot.Encoding)
                : r.Snapshot.ContentSha256,
        }).ToArray();

        int changedCount = results.Count(r => r.Changed);
        object data = new
        {
            workspace_path = workspacePath,
            require_workspace = requireWorkspace,
            workspace_context = workspaceContext is null ? null : WorkspaceContextPayload.Build(workspaceContext),
            apply_changes = apply,
            organize_usings = organizeUsings,
            span_scoped = isSingleFileScoped,
            total_files = results.Count,
            changed_file_count = changedCount,
            wrote_file_count = writtenPaths.Count,
            changed = changedCount > 0,
            wrote_file = writtenPaths.Count > 0,
            truncated,
            files = filePayloads,
            hot_workspace_refresh = hotWorkspaceRefresh,
        };

        if (writeError is not null)
        {
            return new CommandExecutionResult(data, new[] { writeError });
        }

        return new CommandExecutionResult(data, Array.Empty<CommandError>());
    }

    internal static async Task<string> FormatSourceTextAsync(
        string filePath,
        string sourceText,
        string lineEnding,
        IReadOnlyList<TextSpan>? spans,
        Document? existingDocument,
        CancellationToken cancellationToken)
    {
        if (existingDocument is not null)
        {
            SourceText text = SourceText.From(sourceText);
            Document updatedDoc = existingDocument.WithText(text);
            return await FormatRoslynDocumentAsync(updatedDoc, lineEnding, spans, cancellationToken).ConfigureAwait(false);
        }

        using AdhocWorkspace workspace = new(MefHostServices.DefaultHost);
        ProjectId projectId = ProjectId.CreateNewId();
        DocumentId documentId = DocumentId.CreateNewId(projectId);
        Solution solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "RoslynSkills.Format", "RoslynSkills.Format", LanguageNames.CSharp))
            .AddDocument(DocumentInfo.Create(
                documentId,
                Path.GetFileName(filePath),
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(sourceText), VersionStamp.Create(), filePath)),
                filePath: filePath));
        Document adhocDoc = solution.GetDocument(documentId)!;
        return await FormatRoslynDocumentAsync(adhocDoc, lineEnding, spans, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> FormatDocumentTextAsync(
        CommandFileAnalysis analysis,
        string sourceText,
        string lineEnding,
        TextSpan? explicitSpan,
        bool organizeUsings,
        CancellationToken cancellationToken)
    {
        string workingText = sourceText;
        TextSpan? effectiveSpan = explicitSpan;

        if (organizeUsings)
        {
            SyntaxTree tree = CSharpSyntaxTree.ParseText(workingText, path: analysis.FilePath, cancellationToken: cancellationToken);
            SyntaxNode root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            if (root is CompilationUnitSyntax cu && cu.Usings.Count > 1)
            {
                SyntaxList<UsingDirectiveSyntax> sorted = SortAndDeduplicateUsings(cu.Usings);
                CompilationUnitSyntax updatedCu = cu.WithUsings(sorted);
                string reorganized = updatedCu.ToFullString();
                if (!string.Equals(reorganized, workingText, StringComparison.Ordinal))
                {
                    int delta = reorganized.Length - workingText.Length;
                    workingText = reorganized;
                    if (effectiveSpan.HasValue)
                    {
                        int shiftedStart = Math.Clamp(effectiveSpan.Value.Start + delta, 0, workingText.Length);
                        int shiftedLength = Math.Clamp(effectiveSpan.Value.Length, 0, workingText.Length - shiftedStart);
                        effectiveSpan = new TextSpan(shiftedStart, shiftedLength);
                    }
                }
            }
        }

        IReadOnlyList<TextSpan>? spans = effectiveSpan.HasValue ? new[] { effectiveSpan.Value } : null;
        return await FormatSourceTextAsync(
                analysis.FilePath,
                workingText,
                lineEnding,
                spans,
                analysis.Document,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> FormatRoslynDocumentAsync(
        Document document,
        string lineEnding,
        IReadOnlyList<TextSpan>? spans,
        CancellationToken cancellationToken)
    {
#pragma warning disable CS0618 // Document.GetOptionsAsync returns the document's merged .editorconfig/workspace OptionSet.
        OptionSet options = await document.GetOptionsAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CS0618
        OptionSet optionsWithNewLine = options.WithChangedOption(
            FormattingOptions.NewLine,
            document.Project.Language,
            lineEnding);

        Document formatted = spans is not null && spans.Count > 0
            ? await Formatter.FormatAsync(document, spans, optionsWithNewLine, cancellationToken).ConfigureAwait(false)
            : await Formatter.FormatAsync(document, optionsWithNewLine, cancellationToken).ConfigureAwait(false);

        SourceText formattedText = await formatted.GetTextAsync(cancellationToken).ConfigureAwait(false);
        return formattedText.ToString();
    }

    private static SyntaxList<UsingDirectiveSyntax> SortAndDeduplicateUsings(SyntaxList<UsingDirectiveSyntax> usings)
    {
        // Preserve any leading file header comment trivia attached to the first using directive.
        SyntaxTriviaList preservedHeaderTrivia = usings[0].GetLeadingTrivia();
        SyntaxTriviaList trailingEol = usings[^1].GetTrailingTrivia();
        if (trailingEol.Count == 0)
        {
            trailingEol = SyntaxFactory.TriviaList(SyntaxFactory.LineFeed);
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        List<UsingDirectiveSyntax> unique = new(usings.Count);
        foreach (UsingDirectiveSyntax u in usings)
        {
            string key = u.NormalizeWhitespace().ToFullString();
            if (seen.Add(key))
            {
                unique.Add(u);
            }
        }

        List<UsingDirectiveSyntax> ordered = unique
            .OrderBy(GetUsingGroupOrder)
            .ThenBy(GetUsingSortKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(GetUsingSortKey, StringComparer.Ordinal)
            .ToList();

        List<UsingDirectiveSyntax> normalized = new(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            UsingDirectiveSyntax item = ordered[i];
            SyntaxTriviaList leading = i == 0 ? preservedHeaderTrivia : SyntaxTriviaList.Empty;
            SyntaxTriviaList trailing = i == ordered.Count - 1
                ? trailingEol
                : SyntaxFactory.TriviaList(SyntaxFactory.CarriageReturnLineFeed);
            normalized.Add(item.WithLeadingTrivia(leading).WithTrailingTrivia(trailing));
        }

        return SyntaxFactory.List(normalized);
    }

    private static int GetUsingGroupOrder(UsingDirectiveSyntax u)
    {
        bool isGlobal = u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);
        bool isStatic = u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword);
        bool isAlias = u.Alias is not null;
        string name = u.Name?.ToString() ?? string.Empty;
        bool isSystem = string.Equals(name, "System", StringComparison.Ordinal) ||
                        name.StartsWith("System.", StringComparison.Ordinal);

        int globalOffset = isGlobal ? 0 : 10;
        if (isAlias)
        {
            return globalOffset + 3;
        }

        if (isStatic)
        {
            return globalOffset + 2;
        }

        return globalOffset + (isSystem ? 0 : 1);
    }

    private static string GetUsingSortKey(UsingDirectiveSyntax u)
        => u.Alias is not null
            ? $"{u.Alias.Name.Identifier.ValueText}={u.Name}"
            : u.Name?.ToString() ?? string.Empty;

    private static (TextSpan? Span, CommandError? Error) ResolveFormatSpan(
        CommandFileAnalysis analysis,
        string? memberName,
        int? startLine,
        int? endLine)
    {
        SourceText sourceText = analysis.SourceText;
        if (!string.IsNullOrWhiteSpace(memberName))
        {
            MemberDeclarationSyntax? member = analysis.Root
                .DescendantNodes()
                .OfType<MemberDeclarationSyntax>()
                .FirstOrDefault(m => string.Equals(GetMemberSimpleName(m), memberName, StringComparison.Ordinal));
            if (member is null)
            {
                return (null, new CommandError("member_not_found", $"Member '{memberName}' was not found in '{analysis.FilePath}'."));
            }

            return (member.FullSpan, null);
        }

        if (startLine is null && endLine is null)
        {
            return (null, null);
        }

        int effectiveStart = startLine ?? 1;
        int effectiveEnd = endLine ?? sourceText.Lines.Count;
        if (effectiveStart > sourceText.Lines.Count)
        {
            return (null, new CommandError("invalid_input", $"Requested start_line '{effectiveStart}' exceeds file line count ({sourceText.Lines.Count})."));
        }

        effectiveEnd = Math.Min(effectiveEnd, sourceText.Lines.Count);
        int startPos = sourceText.Lines[effectiveStart - 1].Start;
        int endPos = sourceText.Lines[effectiveEnd - 1].End;
        return (TextSpan.FromBounds(startPos, endPos), null);
    }

    private static List<string> CollectTargetFiles(
        JsonElement input,
        string? filePath,
        string? directoryPath,
        int maxFiles,
        out bool truncated)
    {
        bool isTruncated = false;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> results = new();

        void AddFile(string candidate)
        {
            if (results.Count >= maxFiles)
            {
                isTruncated = true;
                return;
            }

            string full = Path.GetFullPath(candidate);
            if (seen.Add(full))
            {
                results.Add(full);
            }
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            AddFile(filePath);
        }

        if (input.TryGetProperty("file_paths", out JsonElement fpProp) && fpProp.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in fpProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    AddFile(item.GetString()!.Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            string fullDir = Path.GetFullPath(directoryPath);
            EnumerationOptions options = new()
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
            };

            foreach (string candidate in Directory.EnumerateFiles(fullDir, "*.cs", options)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (IsIgnoredBuildPath(candidate))
                {
                    continue;
                }

                AddFile(candidate);
                if (isTruncated)
                {
                    break;
                }
            }
        }

        truncated = isTruncated;
        return results;
    }

    private static bool IsIgnoredBuildPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetMemberSimpleName(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax m => m.Identifier.ValueText,
        ConstructorDeclarationSyntax c => c.Identifier.ValueText,
        PropertyDeclarationSyntax p => p.Identifier.ValueText,
        EventDeclarationSyntax e => e.Identifier.ValueText,
        BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
        FieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
        _ => null,
    };

    private static string? GetOptionalString(JsonElement input, string name)
        => input.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? (string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim())
            : null;

    private static int? GetOptionalPositiveInt(JsonElement input, string name, List<CommandError>? errors)
    {
        if (!input.TryGetProperty(name, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int value) || value < 1 || value > 1_000_000)
        {
            errors?.Add(new CommandError("invalid_input", $"Property '{name}' must be an integer between 1 and 1000000."));
            return null;
        }

        return value;
    }

    private sealed record FormattedFileResult(
        string FilePath,
        FileTextSnapshot Snapshot,
        string UpdatedText,
        bool Changed,
        int[] ChangedLines);
}
