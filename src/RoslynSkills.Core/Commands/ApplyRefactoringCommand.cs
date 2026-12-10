using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynSkills.Contracts;
using System.Text.Json;

namespace RoslynSkills.Core.Commands;

public sealed class ApplyRefactoringCommand : IAgentCommand
{
    public CommandDescriptor Descriptor { get; } = new(
        Id: "edit.apply_refactoring",
        Summary: "Discover and apply a built-in Roslyn C# code refactoring (Extract Method, Inline Method/Temp, Introduce Local, Encapsulate Field, Move Type, Invert If, etc.) anchored by --symbol, selection_text, or line/column.",
        InputSchemaVersion: "1.0",
        OutputSchemaVersion: "1.0",
        MutatesState: true,
        RunsOnHotWorkspace: true);

    public IReadOnlyList<CommandError> Validate(JsonElement input)
    {
        List<CommandError> errors = new();
        string? symbolQuery = SymbolQueryResolution.GetOptionalSymbolQuery(input);
        string? filePath = GetOptionalString(input, "file_path");
        string? selectionText = GetOptionalString(input, "selection_text");
        int? line = GetOptionalPositiveInt(input, "line", errors);
        _ = GetOptionalPositiveInt(input, "column", errors);
        int? endLine = GetOptionalPositiveInt(input, "end_line", errors);
        _ = GetOptionalPositiveInt(input, "end_column", errors);
        InputParsing.ValidateOptionalInt(input, "occurrence", errors, minValue: 1, maxValue: 10_000);
        InputParsing.ValidateOptionalInt(input, "max_diagnostics", errors, minValue: 1, maxValue: 500);
        InputParsing.ValidateOptionalBool(input, "apply", errors);
        InputParsing.ValidateOptionalBool(input, "format", errors);
        InputParsing.ValidateOptionalBool(input, "abort_on_new_errors", errors);
        WorkspaceInput.ValidateOptionalWorkspacePath(input, errors);
        WorkspaceInput.ValidateOptionalWorkspaceHandle(input, errors);
        InputParsing.ValidateOptionalBool(input, "require_workspace", errors);

        if (string.IsNullOrWhiteSpace(symbolQuery))
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                errors.Add(new CommandError(
                    "invalid_input",
                    "Provide either 'symbol' (with a bound workspace) or 'file_path' (with 'selection_text' or 'line')."));
                return errors;
            }

            if (!File.Exists(filePath))
            {
                errors.Add(new CommandError("file_not_found", $"Input file '{filePath}' does not exist."));
            }

            if (string.IsNullOrWhiteSpace(selectionText) && line is null)
            {
                errors.Add(new CommandError(
                    "invalid_input",
                    "When targeting by 'file_path', provide either 'selection_text' or 'line' (with optional 'column', 'end_line', 'end_column')."));
            }
        }

        if (line is not null && endLine is not null && endLine.Value < line.Value)
        {
            errors.Add(new CommandError("invalid_input", "'end_line' must be greater than or equal to 'line'."));
        }

        return errors;
    }

    public async Task<CommandExecutionResult> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        List<CommandError> validationErrors = Validate(input).ToList();
        if (validationErrors.Count > 0)
        {
            return new CommandExecutionResult(null, validationErrors);
        }

        string? symbolQuery = SymbolQueryResolution.GetOptionalSymbolQuery(input);
        string? filePath = GetOptionalString(input, "file_path");
        string? memberName = GetOptionalString(input, "member_name");
        string? selectionText = GetOptionalString(input, "selection_text");
        int? occurrence = GetOptionalPositiveInt(input, "occurrence", errors: null);
        int? requestedLine = GetOptionalPositiveInt(input, "line", errors: null);
        int? requestedColumn = GetOptionalPositiveInt(input, "column", errors: null);
        int? requestedEndLine = GetOptionalPositiveInt(input, "end_line", errors: null);
        int? requestedEndColumn = GetOptionalPositiveInt(input, "end_column", errors: null);
        string? requestedTitle = GetOptionalString(input, "refactoring_title");
        string? providerFilter = GetOptionalString(input, "provider");
        bool apply = InputParsing.GetOptionalBool(input, "apply", defaultValue: true);
        bool format = InputParsing.GetOptionalBool(input, "format", defaultValue: true);
        bool abortOnNewErrors = InputParsing.GetOptionalBool(input, "abort_on_new_errors", defaultValue: false);
        int maxDiagnostics = InputParsing.GetOptionalInt(input, "max_diagnostics", defaultValue: 50, minValue: 1, maxValue: 500);
        string? workspacePath = WorkspaceInput.GetOptionalWorkspacePath(input);
        string? workspaceHandle = WorkspaceInput.GetOptionalWorkspaceHandle(input);
        bool requireWorkspace = InputParsing.GetOptionalBool(input, "require_workspace", defaultValue: false);

        TextSpan? symbolResolvedSpan = null;
        if (!string.IsNullOrWhiteSpace(symbolQuery))
        {
            (SymbolQueryResult? resolved, CommandExecutionResult? errorResult) = await SymbolQueryResolution.ResolveAsync(
                input,
                symbolQuery,
                workspacePath,
                targetPredicate: null,
                invalidTargetMessageFormat: string.Empty,
                allowSameTypeOverloads: false,
                cancellationToken).ConfigureAwait(false);
            if (errorResult is not null || resolved is null)
            {
                return errorResult!;
            }

            ISymbol targetSymbol = resolved.Symbols[0];
            Location? sourceLocation = targetSymbol.Locations.FirstOrDefault(l => l.IsInSource && l.SourceTree is not null);
            if (sourceLocation is null || string.IsNullOrWhiteSpace(sourceLocation.SourceTree?.FilePath))
            {
                return new CommandExecutionResult(
                    null,
                    new[] { new CommandError("invalid_target", $"Symbol '{symbolQuery}' does not have a source declaration.") });
            }

            filePath = Path.GetFullPath(sourceLocation.SourceTree.FilePath);
            symbolResolvedSpan = sourceLocation.SourceSpan;
            workspacePath ??= resolved.Workspace.ResolvedWorkspacePath;
        }

        CommandFileAnalysis analysis = await CommandFileAnalysis.LoadAsync(
                filePath!,
                cancellationToken,
                workspacePath,
                workspaceHandle)
            .ConfigureAwait(false);
        CommandExecutionResult? workspaceError = WorkspaceGuard.RequireWorkspaceIfRequested(Descriptor.Id, requireWorkspace, analysis);
        if (workspaceError is not null)
        {
            return workspaceError;
        }

        if (!string.Equals(analysis.Language, LanguageNames.CSharp, StringComparison.Ordinal))
        {
            return new CommandExecutionResult(
                null,
                new[] { new CommandError("invalid_target", $"Command '{Descriptor.Id}' currently supports C# files only.") });
        }

        (TextSpan? targetSpan, CommandError? anchorError) = ResolveTargetSpan(
            analysis,
            symbolResolvedSpan,
            memberName,
            selectionText,
            occurrence,
            requestedLine,
            requestedColumn,
            requestedEndLine,
            requestedEndColumn);
        if (anchorError is not null || !targetSpan.HasValue)
        {
            return new CommandExecutionResult(null, new[] { anchorError ?? new CommandError("invalid_target", "Unable to resolve refactoring selection span.") });
        }

        TextSpan span = targetSpan.Value;
        LinePositionSpan spanLines = analysis.SourceText.Lines.GetLinePositionSpan(span);

        (Document preparedDocument, IDisposable? ownedWorkspace) = await RoslynCodeRefactoringService
            .PrepareDocumentAsync(analysis, cancellationToken)
            .ConfigureAwait(false);

        using (ownedWorkspace)
        {
            IReadOnlyList<RoslynRefactoringCandidate> offered = await RoslynCodeRefactoringService
                .GetRefactoringsAsync(preparedDocument, span, providerFilter, cancellationToken)
                .ConfigureAwait(false);

            if (offered.Count == 0)
            {
                object emptyData = new
                {
                    file_path = analysis.FilePath,
                    workspace_path = workspacePath,
                    require_workspace = requireWorkspace,
                    workspace_context = WorkspaceContextPayload.Build(analysis.WorkspaceContext),
                    selection = FormatSelection(span, spanLines),
                    offered_refactorings = Array.Empty<object>(),
                    selected_refactoring = (object?)null,
                    apply_changes = apply,
                    changed = false,
                    wrote_file = false,
                };

                if (!apply)
                {
                    return new CommandExecutionResult(emptyData, Array.Empty<CommandError>());
                }

                return new CommandExecutionResult(
                    emptyData,
                    new[] { new CommandError("no_refactoring_available", "No headless Roslyn refactoring was offered at the specified selection.") });
            }

            (RoslynRefactoringCandidate? selected, bool ambiguous, CommandError? selectionError) = SelectRefactoring(
                offered,
                requestedTitle,
                providerFilter);

            // Discovery mode: apply=false without a specific selection returns all offered refactorings.
            if (selected is null)
            {
                object discoveryData = new
                {
                    file_path = analysis.FilePath,
                    workspace_path = workspacePath,
                    require_workspace = requireWorkspace,
                    workspace_context = WorkspaceContextPayload.Build(analysis.WorkspaceContext),
                    selection = FormatSelection(span, spanLines),
                    offered_refactorings = offered.Select(r => r.ToMetadata()).ToArray(),
                    selected_refactoring = (object?)null,
                    ambiguous,
                    apply_changes = apply,
                    changed = false,
                    wrote_file = false,
                    changed_file_count = 0,
                    wrote_file_count = 0,
                    changed_files = Array.Empty<object>(),
                };

                if (!apply)
                {
                    return new CommandExecutionResult(discoveryData, Array.Empty<CommandError>());
                }

                return new CommandExecutionResult(
                    discoveryData,
                    new[] { selectionError ?? new CommandError("refactoring_selection_required", "Specify 'refactoring_title' (or 'provider') to select one of the offered refactorings.") });
            }

            Solution initialSolution = preparedDocument.Project.Solution;
            RoslynCodeFixApplyOutcome outcome = await RoslynCodeRefactoringService.ApplyRefactoringAsync(
                    selected,
                    initialSolution,
                    formatChangedSpans: format,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!outcome.Ok || outcome.EditPlan is null)
            {
                return new CommandExecutionResult(
                    new
                    {
                        file_path = analysis.FilePath,
                        workspace_path = workspacePath,
                        require_workspace = requireWorkspace,
                        workspace_context = WorkspaceContextPayload.Build(analysis.WorkspaceContext),
                        selection = FormatSelection(span, spanLines),
                        offered_refactorings = offered.Select(r => r.ToMetadata()).ToArray(),
                        selected_refactoring = selected.ToMetadata(),
                        apply_changes = apply,
                        changed = false,
                        wrote_file = false,
                    },
                    new[] { outcome.Error ?? new CommandError("refactoring_failed", "Refactoring application failed.") });
            }

            SolutionEditPlan editPlan = outcome.EditPlan;
            bool changed = editPlan.ChangedFiles.Count > 0 || outcome.AddedFiles.Count > 0;

            List<DocumentId> diagnosticDocumentIds = editPlan.AffectedDocumentIds.ToList();
            if (!diagnosticDocumentIds.Contains(preparedDocument.Id))
            {
                diagnosticDocumentIds.Add(preparedDocument.Id);
            }

            foreach (AddedSolutionFile addedFile in outcome.AddedFiles)
            {
                if (!diagnosticDocumentIds.Contains(addedFile.DocumentId))
                {
                    diagnosticDocumentIds.Add(addedFile.DocumentId);
                }
            }

            // Compute post-edit diagnostics on the in-memory FinalSolution BEFORE touching disk so
            // abort_on_new_errors can prevent writing broken edits without needing disk rollback.
            IReadOnlyList<Diagnostic> afterDiagnostics = await WorkspaceDiagnostics.GetDiagnosticsForUpdatedSolutionAsync(
                    editPlan.FinalSolution,
                    diagnosticDocumentIds,
                    cancellationToken)
                .ConfigureAwait(false);
            NormalizedDiagnostic[] allNormalizedAfter = CompilationDiagnostics.Normalize(afterDiagnostics);
            NormalizedDiagnostic[] normalizedAfter = allNormalizedAfter.Take(maxDiagnostics).ToArray();
            int afterErrorCount = allNormalizedAfter.Count(d => string.Equals(d.severity, "Error", StringComparison.OrdinalIgnoreCase));
            int afterWarningCount = allNormalizedAfter.Count(d => string.Equals(d.severity, "Warning", StringComparison.OrdinalIgnoreCase));

            int? beforeErrorCount = null;
            bool abortedDueToNewErrors = false;
            if (abortOnNewErrors && apply && changed)
            {
                IReadOnlyList<Diagnostic> beforeDiagnostics = await WorkspaceDiagnostics.GetDiagnosticsForUpdatedSolutionAsync(
                        initialSolution,
                        diagnosticDocumentIds.Where(id => initialSolution.GetDocument(id) is not null).ToArray(),
                        cancellationToken)
                    .ConfigureAwait(false);
                beforeErrorCount = CompilationDiagnostics.Normalize(beforeDiagnostics)
                    .Count(d => string.Equals(d.severity, "Error", StringComparison.OrdinalIgnoreCase));
                if (afterErrorCount > beforeErrorCount.Value)
                {
                    abortedDueToNewErrors = true;
                }
            }

            List<string> writtenPaths = new();
            CommandError? writeError = null;
            if (apply && changed && !abortedDueToNewErrors)
            {
                if (editPlan.ChangedFiles.Count > 0)
                {
                    List<AtomicFileWrite> batch = editPlan.ChangedFiles
                        .Select(f => new AtomicFileWrite(
                            FilePath: f.FilePath,
                            UpdatedText: f.UpdatedText,
                            Encoding: f.OriginalSnapshot.Encoding,
                            OriginalBytes: f.OriginalSnapshot.OriginalBytes,
                            ExpectedOriginalSha256: f.OriginalSnapshot.ContentSha256))
                        .ToList();
                    AtomicBatchWriteResult commitResult = await EditFileText
                        .WriteAtomicBatchAsync(batch, cancellationToken)
                        .ConfigureAwait(false);
                    if (!commitResult.Succeeded)
                    {
                        writeError = new CommandError(
                            commitResult.ErrorCode ?? "refactoring_write_failed",
                            commitResult.ErrorMessage ?? "Atomic write failed while committing refactoring.");
                    }
                    else
                    {
                        writtenPaths.AddRange(commitResult.WrittenPaths);
                    }
                }

                if (writeError is null)
                {
                    foreach (AddedSolutionFile addedFile in outcome.AddedFiles)
                    {
                        string? parentDir = Path.GetDirectoryName(addedFile.FilePath);
                        if (!string.IsNullOrWhiteSpace(parentDir))
                        {
                            Directory.CreateDirectory(parentDir);
                        }

                        await EditFileText.WriteAsync(
                                addedFile.FilePath,
                                addedFile.Text,
                                EditFileText.Utf8NoBom,
                                cancellationToken)
                            .ConfigureAwait(false);
                        writtenPaths.Add(addedFile.FilePath);
                    }
                }
            }

            object hotWorkspaceRefresh = await HotWorkspaceEditRefresh.RefreshAfterWriteAsync(
                    writtenPaths,
                    wroteFile: writtenPaths.Count > 0,
                    allowAddDocuments: outcome.AddedFiles.Count > 0,
                    cancellationToken)
                .ConfigureAwait(false);

            HashSet<string> writtenPathSet = new(writtenPaths, StringComparer.OrdinalIgnoreCase);
            List<object> changedFilePayloads = new(editPlan.ChangedFiles.Count + outcome.AddedFiles.Count);
            foreach (ChangedSolutionFile changedFile in editPlan.ChangedFiles)
            {
                changedFilePayloads.Add(new
                {
                    file_path = changedFile.FilePath,
                    added = false,
                    wrote_file = writtenPathSet.Contains(changedFile.FilePath),
                    replacement_count = changedFile.ReplacementCount,
                    changed_line_count = changedFile.ChangedLines.Length,
                    changed_lines = changedFile.ChangedLines,
                    original_sha256 = changedFile.OriginalSnapshot.ContentSha256,
                    current_sha256 = EditFileText.ComputeEncodedSha256(changedFile.UpdatedText, changedFile.OriginalSnapshot.Encoding),
                });
            }

            foreach (AddedSolutionFile addedFile in outcome.AddedFiles)
            {
                changedFilePayloads.Add(new
                {
                    file_path = addedFile.FilePath,
                    added = true,
                    wrote_file = writtenPathSet.Contains(addedFile.FilePath),
                    replacement_count = 1,
                    changed_line_count = addedFile.Text.Split('\n').Length,
                    changed_lines = Array.Empty<int>(),
                    original_sha256 = (string?)null,
                    current_sha256 = EditFileText.ComputeEncodedSha256(addedFile.Text, EditFileText.Utf8NoBom),
                });
            }

            object data = new
            {
                file_path = analysis.FilePath,
                workspace_path = workspacePath,
                require_workspace = requireWorkspace,
                workspace_context = WorkspaceContextPayload.Build(analysis.WorkspaceContext),
                selection = FormatSelection(span, spanLines),
                offered_refactorings = offered.Select(r => r.ToMetadata()).ToArray(),
                selected_refactoring = selected.ToMetadata(),
                apply_changes = apply,
                formatted = format,
                abort_on_new_errors = abortOnNewErrors,
                aborted_due_to_new_errors = abortedDueToNewErrors,
                errors_before_edit = beforeErrorCount,
                changed,
                wrote_file = writtenPaths.Count > 0,
                changed_file_count = changedFilePayloads.Count,
                wrote_file_count = writtenPaths.Count,
                changed_files = changedFilePayloads,
                hot_workspace_refresh = hotWorkspaceRefresh,
                diagnostics_after_edit = new
                {
                    total = afterDiagnostics.Count,
                    returned = normalizedAfter.Length,
                    errors = afterErrorCount,
                    warnings = afterWarningCount,
                    diagnostics = normalizedAfter,
                },
            };

            if (abortedDueToNewErrors)
            {
                return new CommandExecutionResult(
                    data,
                    new[]
                    {
                        new CommandError(
                            "error_regression",
                            $"Refactoring '{selected.Title}' introduced new compiler errors ({beforeErrorCount} -> {afterErrorCount}) and was aborted because 'abort_on_new_errors=true'. No files were modified."),
                    });
            }

            if (writeError is not null)
            {
                return new CommandExecutionResult(data, new[] { writeError });
            }

            return new CommandExecutionResult(data, Array.Empty<CommandError>());
        }
    }

    private static (TextSpan? Span, CommandError? Error) ResolveTargetSpan(
        CommandFileAnalysis analysis,
        TextSpan? symbolResolvedSpan,
        string? memberName,
        string? selectionText,
        int? occurrence,
        int? line,
        int? column,
        int? endLine,
        int? endColumn)
    {
        if (symbolResolvedSpan.HasValue)
        {
            return (symbolResolvedSpan.Value, null);
        }

        SourceText sourceText = analysis.SourceText;

        if (!string.IsNullOrWhiteSpace(selectionText))
        {
            int searchStart = 0;
            int searchEnd = sourceText.Length;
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

                searchStart = member.SpanStart;
                searchEnd = member.Span.End;
            }

            string slice = sourceText.ToString(TextSpan.FromBounds(searchStart, searchEnd));
            List<int> offsets = FindAllOccurrences(slice, selectionText);
            if (offsets.Count == 0)
            {
                // Normalize line endings if caller passed LF on a CRLF file or vice versa.
                string normalizedSlice = slice.Replace("\r\n", "\n");
                string normalizedNeedle = selectionText.Replace("\r\n", "\n");
                if (normalizedSlice.Contains(normalizedNeedle, StringComparison.Ordinal))
                {
                    string altNeedle = selectionText.Contains("\r\n", StringComparison.Ordinal)
                        ? selectionText.Replace("\r\n", "\n")
                        : selectionText.Replace("\n", "\r\n");
                    offsets = FindAllOccurrences(slice, altNeedle);
                    if (offsets.Count > 0)
                    {
                        selectionText = altNeedle;
                    }
                }
            }

            if (offsets.Count == 0)
            {
                return (null, new CommandError("selection_not_found", $"Text '{Truncate(selectionText, 80)}' was not found in target scope of '{analysis.FilePath}'."));
            }

            if (offsets.Count > 1 && occurrence is null)
            {
                int[] lines = offsets
                    .Select(o => sourceText.Lines.GetLineFromPosition(searchStart + o).LineNumber + 1)
                    .ToArray();
                return (null, new CommandError(
                    "ambiguous_selection",
                    $"Text '{Truncate(selectionText, 80)}' matched {offsets.Count} times (lines {string.Join(", ", lines)}). Pass 'occurrence' (1..{offsets.Count}) or narrow with 'member_name'."));
            }

            int selectedIndex = (occurrence ?? 1) - 1;
            if (selectedIndex < 0 || selectedIndex >= offsets.Count)
            {
                return (null, new CommandError(
                    "invalid_input",
                    $"Requested occurrence {occurrence} is out of range (matched {offsets.Count} time(s))."));
            }

            int start = searchStart + offsets[selectedIndex];
            return (new TextSpan(start, selectionText.Length), null);
        }

        if (line is null)
        {
            return (null, new CommandError("invalid_input", "Provide 'symbol', 'selection_text', or 'line'."));
        }

        if (line.Value > sourceText.Lines.Count)
        {
            return (null, new CommandError("invalid_input", $"Requested line '{line.Value}' exceeds file line count ({sourceText.Lines.Count})."));
        }

        TextLine startTextLine = sourceText.Lines[line.Value - 1];
        int startColZero = column.HasValue
            ? Math.Clamp(column.Value - 1, 0, startTextLine.Span.Length)
            : GetFirstNonWhitespaceColumn(startTextLine);
        int startPos = startTextLine.Start + startColZero;

        if (endLine is null && endColumn is null)
        {
            return (new TextSpan(startPos, 0), null);
        }

        int effectiveEndLine = endLine ?? line.Value;
        if (effectiveEndLine > sourceText.Lines.Count)
        {
            return (null, new CommandError("invalid_input", $"Requested end_line '{effectiveEndLine}' exceeds file line count ({sourceText.Lines.Count})."));
        }

        TextLine endTextLine = sourceText.Lines[effectiveEndLine - 1];
        int endColZero = endColumn.HasValue
            ? Math.Clamp(endColumn.Value - 1, 0, endTextLine.Span.Length)
            : endTextLine.Span.Length;
        int endPos = endTextLine.Start + endColZero;
        if (endPos < startPos)
        {
            return (null, new CommandError("invalid_input", "Selection end position precedes selection start position."));
        }

        return (TextSpan.FromBounds(startPos, endPos), null);
    }

    private static (RoslynRefactoringCandidate? Selected, bool Ambiguous, CommandError? Error) SelectRefactoring(
        IReadOnlyList<RoslynRefactoringCandidate> offered,
        string? requestedTitle,
        string? providerFilter)
    {
        if (!string.IsNullOrWhiteSpace(requestedTitle))
        {
            List<RoslynRefactoringCandidate> exact = offered
                .Where(r => string.Equals(r.Title, requestedTitle, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (exact.Count == 1)
            {
                return (exact[0], false, null);
            }

            List<RoslynRefactoringCandidate> partial = offered
                .Where(r => r.Title.Contains(requestedTitle, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrWhiteSpace(r.ParentTitle) &&
                             $"{r.ParentTitle}: {r.Title}".Contains(requestedTitle, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (partial.Count == 1)
            {
                return (partial[0], false, null);
            }

            if (partial.Count > 1)
            {
                string titles = string.Join(", ", partial.Take(10).Select(r => $"'{r.Title}'"));
                return (null, true, new CommandError(
                    "ambiguous_refactoring",
                    $"Multiple refactorings match '{requestedTitle}': {titles}. Pass an exact 'refactoring_title' or 'provider'."));
            }

            string available = string.Join(", ", offered.Take(10).Select(r => $"'{r.Title}'"));
            return (null, false, new CommandError(
                "refactoring_not_found",
                $"No offered refactoring matched '{requestedTitle}'. Available: {available}."));
        }

        if (!string.IsNullOrWhiteSpace(providerFilter) && offered.Count == 1)
        {
            return (offered[0], false, null);
        }

        if (offered.Count == 1)
        {
            return (offered[0], false, null);
        }

        string preview = string.Join(", ", offered.Take(10).Select(r => $"'{r.Title}' ({r.ProviderName})"));
        return (null, true, new CommandError(
            "refactoring_selection_required",
            $"Multiple Roslyn refactorings are available ({offered.Count}): {preview}. Re-run with 'refactoring_title' (or 'apply=false' to inspect all)."));
    }

    private static object FormatSelection(TextSpan span, LinePositionSpan lineSpan) => new
    {
        span_start = span.Start,
        span_length = span.Length,
        start_line = lineSpan.Start.Line + 1,
        start_column = lineSpan.Start.Character + 1,
        end_line = lineSpan.End.Line + 1,
        end_column = lineSpan.End.Character + 1,
    };

    private static List<int> FindAllOccurrences(string haystack, string needle)
    {
        List<int> results = new();
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            results.Add(idx);
            idx += Math.Max(1, needle.Length);
        }

        return results;
    }

    private static int GetFirstNonWhitespaceColumn(TextLine line)
    {
        string text = line.ToString();
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return 0;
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

    private static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..maxChars] + "...";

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
}
