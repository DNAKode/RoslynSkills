#nullable enable
using System.Globalization;
using System.Text;
using System.Text.Json;
using RoslynSkills.Contracts;

namespace RoslynSkills.McpServer;

/// <summary>
/// Renders <see cref="CommandEnvelope"/> results into compact, LLM-native plain text for MCP <c>content[0].text</c>
/// while <c>structuredContent</c> preserves the full JSON envelope. Cuts typical navigation/context/search payload sizes
/// by 5x–25x, eliminates JSON string escaping around C# source code, and avoids tool-output truncation spillovers.
/// </summary>
internal static class McpCompactTextFormatter
{
    public static string Format(CommandEnvelope envelope, JsonElement requestInput, JsonSerializerOptions jsonOptions)
    {
        try
        {
            string? baseRoot = ResolveBaseRoot(requestInput, envelope);
            if (!envelope.Ok)
            {
                return FormatError(envelope, baseRoot);
            }

            if (envelope.Data is null)
            {
                return $"{envelope.CommandId} ok{FormatTimingSuffix(envelope)}";
            }

            JsonElement data = envelope.Data is JsonElement existing
                ? existing
                : JsonSerializer.SerializeToElement(envelope.Data, jsonOptions);

            if (data.ValueKind != JsonValueKind.Object)
            {
                return $"{envelope.CommandId} ok{FormatTimingSuffix(envelope)}\n{data.GetRawText()}";
            }

            string? formatted = envelope.CommandId.ToLowerInvariant() switch
            {
                "ctx.search_text" => FormatSearchText(data, envelope, baseRoot),
                "ctx.member_source" => FormatMemberSource(data, envelope, baseRoot),
                "ctx.read_window" => FormatReadWindow(data, envelope, baseRoot),
                "ctx.symbol_context" => FormatSymbolContext(data, envelope, baseRoot),
                "ctx.file_outline" => FormatFileOutline(data, envelope, baseRoot),
                "nav.find_references" => FormatFindReferences(data, envelope, baseRoot),
                "nav.find_invocations" => FormatFindInvocations(data, envelope, baseRoot),
                "nav.find_implementations" => FormatFindImplementations(data, envelope, baseRoot),
                "nav.call_hierarchy" => FormatCallHierarchy(data, envelope, baseRoot),
                "nav.go_to_definition" => FormatGoToDefinition(data, envelope, baseRoot),
                "nav.find_symbol" => FormatFindSymbol(data, envelope, baseRoot),
                "diag.get_workspace_snapshot" => FormatDiagSnapshot(data, envelope, baseRoot),
                "edit.transaction" => FormatEditTransaction(data, envelope, baseRoot),
                "edit.rename_symbol" => FormatEditGeneric("edit.rename_symbol", data, envelope, baseRoot),
                "edit.change_signature" => FormatEditGeneric("edit.change_signature", data, envelope, baseRoot),
                "edit.apply_refactoring" => FormatEditRefactoring(data, envelope, baseRoot),
                "edit.apply_code_fix" => FormatEditGeneric("edit.apply_code_fix", data, envelope, baseRoot),
                "edit.format_document" => FormatEditGeneric("edit.format_document", data, envelope, baseRoot),
                "edit.update_usings" => FormatEditGeneric("edit.update_usings", data, envelope, baseRoot),
                "daemon.list" => FormatDaemonList(data, envelope),
                "daemon.stop" => FormatDaemonStop(data, envelope),
                "workspace.preload" or "workspace.use" => FormatWorkspacePreload(data, envelope, baseRoot),
                "workspace.status" => FormatWorkspaceStatus(data, envelope, baseRoot),
                "workspace.refresh" => FormatWorkspaceRefresh(data, envelope, baseRoot),
                "workspace.list" => FormatWorkspaceList(data, envelope, baseRoot),
                "workspace.close" => FormatWorkspaceClose(data, envelope),
                _ => null,
            };

            if (!string.IsNullOrEmpty(formatted))
            {
                return formatted;
            }

            return FormatCompactFallback(envelope, data, jsonOptions);
        }
        catch
        {
            return JsonSerializer.Serialize(envelope, jsonOptions);
        }
    }

    private static string FormatError(CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        sb.Append("ERROR [").Append(envelope.CommandId).Append(']');
        if (envelope.Errors.Count == 0)
        {
            sb.Append(": ").Append(envelope.Summary ?? "command failed");
            return sb.ToString();
        }

        for (int i = 0; i < envelope.Errors.Count; i++)
        {
            CommandError err = envelope.Errors[i];
            if (i == 0)
            {
                sb.Append(' ').Append(err.Code).Append(": ").Append(err.Message);
            }
            else
            {
                sb.AppendLine().Append("  ").Append(err.Code).Append(": ").Append(err.Message);
            }

            if (err.Details is not null)
            {
                AppendCompactErrorDetails(sb, err.Details, baseRoot);
            }
        }

        if (envelope.Data is JsonElement data && data.ValueKind == JsonValueKind.Object)
        {
            AppendInlineDiagnostics(sb, data, "diagnostics_after_edit", baseRoot);
        }

        return sb.ToString();
    }

    private static void AppendCompactErrorDetails(StringBuilder sb, object details, string? baseRoot)
    {
        try
        {
            JsonElement el = details is JsonElement existing
                ? existing
                : JsonSerializer.SerializeToElement(details);
            if (el.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (el.TryGetProperty("candidates", out JsonElement cands) && cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
            {
                sb.AppendLine().Append("Candidates:");
                int shown = 0;
                foreach (JsonElement c in cands.EnumerateArray())
                {
                    if (shown++ >= 12)
                    {
                        sb.AppendLine().Append("  ... (").Append(cands.GetArrayLength() - 12).Append(" more)");
                        break;
                    }

                    string? sym = Str(c, "symbol_display") ?? Str(c, "display") ?? Str(c, "signature") ?? Str(c, "name");
                    string? fp = Str(c, "file_path");
                    int? ln = Int(c, "line");
                    sb.AppendLine().Append("  - ").Append(sym ?? c.GetRawText());
                    if (!string.IsNullOrWhiteSpace(fp))
                    {
                        sb.Append(" (").Append(Rel(fp, baseRoot));
                        if (ln.HasValue)
                        {
                            sb.Append(':').Append(ln.Value);
                        }

                        sb.Append(')');
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static string FormatSearchText(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        if (Bool(data, "batched") == true && data.TryGetProperty("results", out JsonElement results) && results.ValueKind == JsonValueKind.Array)
        {
            int qCount = Int(data, "query_count") ?? results.GetArrayLength();
            int totalAll = Int(data, "total_matches") ?? 0;
            string source = ShortSource(Str(data, "text_source"));
            sb.Append("search batch (").Append(qCount).Append(" queries, ").Append(totalAll).Append(" matches");
            if (!string.IsNullOrEmpty(source))
            {
                sb.Append(", ").Append(source);
            }

            sb.Append(FormatTimingSuffix(envelope)).Append(')');
            foreach (JsonElement item in results.EnumerateArray())
            {
                sb.AppendLine();
                string? label = Str(item, "label");
                if (Bool(item, "ok") != true)
                {
                    sb.Append("[").Append(label ?? Int(item, "index")?.ToString(CultureInfo.InvariantCulture) ?? "?").Append("] ERROR");
                    continue;
                }

                if (item.TryGetProperty("result", out JsonElement inner) && inner.ValueKind == JsonValueKind.Object)
                {
                    if (!string.IsNullOrWhiteSpace(label))
                    {
                        sb.Append("## ").Append(label).AppendLine();
                    }

                    AppendSingleSearchText(sb, inner, null, baseRoot);
                }
            }

            return sb.ToString().TrimEnd();
        }

        AppendSingleSearchText(sb, data, envelope, baseRoot);
        return sb.ToString().TrimEnd();
    }

    private static void AppendSingleSearchText(StringBuilder sb, JsonElement data, CommandEnvelope? envelope, string? baseRoot)
    {
        string patternsLabel = FormatPatternsLabel(data);
        int total = Int(data, "total_matches") ?? 0;
        int returned = Int(data, "returned_matches") ?? 0;
        int filesWith = Int(data, "files_with_matches") ?? 0;
        int filesScanned = Int(data, "files_scanned") ?? 0;
        string? textSource = null;
        int? indexedDocs = null;
        if (data.TryGetProperty("analysis_scope", out JsonElement scope) && scope.ValueKind == JsonValueKind.Object)
        {
            textSource = ShortSource(Str(scope, "text_source"));
            indexedDocs = Int(scope, "indexed_documents");
        }

        string? syntaxFilter = data.TryGetProperty("query", out JsonElement q) && q.ValueKind == JsonValueKind.Object
            ? Str(q, "syntax_filter")
            : null;

        sb.Append("search ").Append(patternsLabel).Append(" (").Append(total).Append(" matches in ").Append(filesWith).Append(" files");
        if (!string.IsNullOrWhiteSpace(syntaxFilter) && !string.Equals(syntaxFilter, "any", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(", filter=").Append(syntaxFilter);
        }

        if (!string.IsNullOrEmpty(textSource))
        {
            sb.Append(", ").Append(textSource);
            if (indexedDocs.HasValue)
            {
                sb.Append(' ').Append(indexedDocs.Value).Append(" docs");
            }
        }
        else if (filesScanned > 0)
        {
            sb.Append(", scanned ").Append(filesScanned);
        }

        if (envelope is not null)
        {
            sb.Append(FormatTimingSuffix(envelope));
        }

        sb.Append(')');

        if (data.TryGetProperty("matches", out JsonElement matches) && matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() > 0)
        {
            sb.Append(':');
            foreach (JsonElement m in matches.EnumerateArray())
            {
                string file = Rel(Str(m, "file_path") ?? Str(m, "relative_path") ?? "?", baseRoot);
                int line = Int(m, "line") ?? 0;
                int? col = Int(m, "column");
                string? ctxKind = Str(m, "syntax_context") ?? Str(m, "context_kind");
                string? enclosing = ShortSymbol(Str(m, "enclosing_symbol"));
                string text = StripLeadingLineNumber(CleanOneLine(Str(m, "line_text") ?? Str(m, "preview") ?? Str(m, "match_text") ?? string.Empty));

                sb.AppendLine().Append(file).Append(':').Append(line);
                if (col.HasValue && col.Value > 0)
                {
                    sb.Append(':').Append(col.Value);
                }

                if (!string.IsNullOrWhiteSpace(ctxKind) || !string.IsNullOrWhiteSpace(enclosing))
                {
                    sb.Append(" [");
                    if (!string.IsNullOrWhiteSpace(ctxKind))
                    {
                        sb.Append(ctxKind);
                    }

                    if (!string.IsNullOrWhiteSpace(enclosing))
                    {
                        if (!string.IsNullOrWhiteSpace(ctxKind))
                        {
                            sb.Append(", ");
                        }

                        sb.Append(enclosing);
                    }

                    sb.Append(']');
                }

                if (!string.IsNullOrEmpty(text))
                {
                    sb.Append(' ').Append(text);
                }
            }

            int omitted = Int(data, "omitted_matches") ?? Math.Max(0, total - returned);
            if (omitted > 0 || Bool(data, "truncated") == true)
            {
                sb.AppendLine().Append("... (+").Append(omitted).Append(" more; narrow roots/file_path or pass max_returned_matches)");
            }
        }
    }

    private static string FormatMemberSource(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string? sym = null;
        string? file = Str(data, "file_path");
        string? sha = Str(data, "file_sha256");
        string? mode = Str(data, "mode");
        int? startLine = null;
        int? endLine = null;
        int? lineCount = null;
        string? text = null;
        bool truncated = false;

        if (data.TryGetProperty("member", out JsonElement memberObj) && memberObj.ValueKind == JsonValueKind.Object)
        {
            sym = ShortSymbol(Str(memberObj, "symbol_display") ?? Str(memberObj, "member_name"));
            startLine = Int(memberObj, "source_start_line") ?? Int(memberObj, "declaration_start_line");
            endLine = Int(memberObj, "source_end_line") ?? Int(memberObj, "declaration_end_line");
            lineCount = Int(memberObj, "source_line_count");
        }

        if (sym is null && data.TryGetProperty("symbol", out JsonElement symObj) && symObj.ValueKind == JsonValueKind.Object)
        {
            sym = ShortSymbol(Str(symObj, "symbol_display") ?? Str(symObj, "name"));
        }

        if (data.TryGetProperty("query", out JsonElement queryObj) && queryObj.ValueKind == JsonValueKind.Object)
        {
            file ??= Str(queryObj, "file_path");
            mode ??= Str(queryObj, "mode");
            sym ??= ShortSymbol(Str(queryObj, "symbol") ?? Str(queryObj, "member_name"));
        }

        if (data.TryGetProperty("source", out JsonElement src) && src.ValueKind == JsonValueKind.Object)
        {
            startLine ??= Int(src, "start_line");
            endLine ??= Int(src, "end_line");
            lineCount ??= Int(src, "line_count");
            text = Str(src, "text") ?? Str(src, "content");
            truncated = Bool(src, "truncated") == true;
            file ??= Str(src, "file_path");
            sha ??= Str(src, "file_sha256");
        }
        else
        {
            startLine ??= Int(data, "start_line");
            endLine ??= Int(data, "end_line");
            text = Str(data, "content") ?? Str(data, "text");
        }

        sb.Append("member ").Append(sym ?? "?");
        if (!string.IsNullOrWhiteSpace(mode))
        {
            sb.Append(" [").Append(mode).Append(']');
        }

        sb.Append(" — ").Append(Rel(file ?? "?", baseRoot));
        if (startLine.HasValue)
        {
            sb.Append(':').Append(startLine.Value);
            if (endLine.HasValue)
            {
                sb.Append('-').Append(endLine.Value);
            }
        }

        sb.Append(" (");
        if (lineCount.HasValue)
        {
            sb.Append(lineCount.Value).Append(" lines");
        }

        if (!string.IsNullOrWhiteSpace(sha))
        {
            if (lineCount.HasValue)
            {
                sb.Append(", ");
            }

            sb.Append("sha256=").Append(sha);
        }

        sb.Append(FormatTimingSuffix(envelope)).Append(')');
        if (truncated)
        {
            sb.Append(" [TRUNCATED]");
        }

        if (!string.IsNullOrEmpty(text))
        {
            sb.AppendLine().Append(text.TrimEnd('\r', '\n'));
        }

        return sb.ToString();
    }

    private static string FormatReadWindow(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string file = Rel(Str(data, "file_path") ?? "?", baseRoot);
        int? start = Int(data, "start_line");
        int? end = Int(data, "end_line");
        int? totalLines = Int(data, "total_lines");
        string? sha = Str(data, "file_sha256") ?? Str(data, "content_sha256");
        string? content = Str(data, "content") ?? Str(data, "text");

        sb.Append("window ").Append(file);
        if (start.HasValue)
        {
            sb.Append(':').Append(start.Value);
            if (end.HasValue)
            {
                sb.Append('-').Append(end.Value);
            }
        }

        sb.Append(" (");
        if (totalLines.HasValue)
        {
            sb.Append("of ").Append(totalLines.Value).Append(" lines");
        }

        if (!string.IsNullOrWhiteSpace(sha))
        {
            if (totalLines.HasValue)
            {
                sb.Append(", ");
            }

            sb.Append("sha256=").Append(sha);
        }

        sb.Append(FormatTimingSuffix(envelope)).Append(')');
        if (!string.IsNullOrEmpty(content))
        {
            sb.AppendLine().Append(content.TrimEnd('\r', '\n'));
        }

        return sb.ToString();
    }

    private static string FormatSymbolContext(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string symDisplay = "?";
        string? symKind = null;
        string? access = null;
        string? file = null;
        int? line = null;
        string? sha = null;
        if (data.TryGetProperty("symbol", out JsonElement sym) && sym.ValueKind == JsonValueKind.Object)
        {
            symDisplay = ShortSymbol(Str(sym, "symbol_display") ?? Str(sym, "name")) ?? "?";
            symKind = Str(sym, "symbol_kind");
            access = Str(sym, "accessibility");
            file = Str(sym, "file_path");
            line = Int(sym, "line");
            sha = Str(sym, "file_sha256");
        }

        sb.Append("context ");
        if (!string.IsNullOrWhiteSpace(access))
        {
            sb.Append(access).Append(' ');
        }

        if (!string.IsNullOrWhiteSpace(symKind))
        {
            sb.Append(symKind).Append(' ');
        }

        sb.Append(symDisplay);

        if (data.TryGetProperty("definition_source", out JsonElement def) && def.ValueKind == JsonValueKind.Object)
        {
            file ??= Str(def, "file_path");
            sha ??= Str(def, "file_sha256");
            int? dStart = Int(def, "declaration_start_line") ?? Int(def, "start_line");
            int? dEnd = Int(def, "declaration_end_line") ?? Int(def, "end_line");
            sb.AppendLine().Append("loc: ").Append(Rel(file ?? "?", baseRoot));
            if (dStart.HasValue)
            {
                sb.Append(':').Append(dStart.Value);
                if (dEnd.HasValue)
                {
                    sb.Append('-').Append(dEnd.Value);
                }
            }

            if (!string.IsNullOrWhiteSpace(sha))
            {
                sb.Append(" sha256=").Append(sha);
            }

            sb.Append(FormatTimingSuffix(envelope));

            string? defText = Str(def, "content") ?? Str(def, "text");
            if (!string.IsNullOrEmpty(defText))
            {
                sb.AppendLine().Append(defText.TrimEnd('\r', '\n'));
                if (Bool(def, "truncated") == true)
                {
                    sb.AppendLine().Append("... (definition truncated; use roslyn_member for full body)");
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(file))
        {
            sb.AppendLine().Append("loc: ").Append(Rel(file, baseRoot));
            if (line.HasValue)
            {
                sb.Append(':').Append(line.Value);
            }

            if (!string.IsNullOrWhiteSpace(sha))
            {
                sb.Append(" sha256=").Append(sha);
            }

            sb.Append(FormatTimingSuffix(envelope));
        }

        // Callers
        HashSet<string>? callerLineKeys = null;
        if (data.TryGetProperty("callers", out JsonElement callers) && callers.ValueKind == JsonValueKind.Object &&
            callers.TryGetProperty("items", out JsonElement callerItems) && callerItems.ValueKind == JsonValueKind.Array && callerItems.GetArrayLength() > 0)
        {
            callerLineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int total = Int(callers, "total_count") ?? callerItems.GetArrayLength();
            sb.AppendLine().Append("Callers (").Append(callerItems.GetArrayLength()).Append('/').Append(total).Append("):");
            foreach (JsonElement item in callerItems.EnumerateArray())
            {
                string who = ShortSymbol(Str(item, "caller")) ?? "?";
                string loc = FormatLoc(Str(item, "file_path"), Int(item, "line"), null, baseRoot);
                callerLineKeys.Add(loc);
                string prev = StripLeadingLineNumber(CleanOneLine(Str(item, "preview") ?? string.Empty));
                sb.AppendLine().Append("  <- ").Append(who).Append(" (").Append(loc).Append(')');
                if (!string.IsNullOrEmpty(prev))
                {
                    sb.Append("  ").Append(Truncate(prev, 110));
                }
            }
        }

        // Callees
        if (data.TryGetProperty("callees", out JsonElement callees) && callees.ValueKind == JsonValueKind.Object &&
            callees.TryGetProperty("items", out JsonElement calleeItems) && calleeItems.ValueKind == JsonValueKind.Array && calleeItems.GetArrayLength() > 0)
        {
            int total = Int(callees, "total_count") ?? calleeItems.GetArrayLength();
            sb.AppendLine().Append("Callees (").Append(calleeItems.GetArrayLength()).Append('/').Append(total).Append("):");
            foreach (JsonElement item in calleeItems.EnumerateArray())
            {
                string who = ShortSymbol(Str(item, "callee")) ?? "?";
                int? ln = Int(item, "line");
                sb.AppendLine().Append("  -> ").Append(who);
                if (ln.HasValue)
                {
                    sb.Append(" (:").Append(ln.Value).Append(')');
                }
            }
        }

        // Implementations
        if (data.TryGetProperty("implementations", out JsonElement impls) && impls.ValueKind == JsonValueKind.Object &&
            impls.TryGetProperty("items", out JsonElement implItems) && implItems.ValueKind == JsonValueKind.Array && implItems.GetArrayLength() > 0)
        {
            int total = Int(impls, "total_count") ?? implItems.GetArrayLength();
            sb.AppendLine().Append("Implementations (").Append(implItems.GetArrayLength()).Append('/').Append(total).Append("):");
            foreach (JsonElement item in implItems.EnumerateArray())
            {
                string who = ShortSymbol(Str(item, "symbol_display") ?? Str(item, "name")) ?? "?";
                string loc = FormatLoc(Str(item, "file_path"), Int(item, "line"), null, baseRoot);
                sb.AppendLine().Append("  = ").Append(who).Append(" (").Append(loc).Append(')');
            }
        }

        // References (skip lines already listed under Callers to avoid duplicate noise)
        if (data.TryGetProperty("references", out JsonElement refs) && refs.ValueKind == JsonValueKind.Object &&
            refs.TryGetProperty("matches", out JsonElement refItems) && refItems.ValueKind == JsonValueKind.Array && refItems.GetArrayLength() > 0)
        {
            int total = Int(refs, "total_matches") ?? Int(refs, "total_returned") ?? refItems.GetArrayLength();
            List<JsonElement> uniqueRefs = new();
            int dedupedCount = 0;
            foreach (JsonElement item in refItems.EnumerateArray())
            {
                string lineKey = FormatLoc(Str(item, "file_path"), Int(item, "line"), null, baseRoot);
                if (callerLineKeys is not null && callerLineKeys.Contains(lineKey))
                {
                    dedupedCount++;
                    continue;
                }

                uniqueRefs.Add(item);
            }

            if (uniqueRefs.Count == 0 && dedupedCount > 0)
            {
                sb.AppendLine().Append("References (").Append(total).Append(" total; all shown in Callers)");
            }
            else
            {
                sb.AppendLine().Append("References (").Append(uniqueRefs.Count).Append('/').Append(total);
                if (dedupedCount > 0)
                {
                    sb.Append("; ").Append(dedupedCount).Append(" in Callers");
                }

                sb.Append("):");
                foreach (JsonElement item in uniqueRefs)
                {
                    string loc = FormatLoc(Str(item, "file_path"), Int(item, "line"), Int(item, "column"), baseRoot);
                    string prev = StripLeadingLineNumber(CleanOneLine(Str(item, "preview") ?? Str(item, "line_text") ?? string.Empty));
                    sb.AppendLine().Append("  ").Append(loc);
                    if (!string.IsNullOrEmpty(prev))
                    {
                        sb.Append(' ').Append(Truncate(prev, 110));
                    }
                }
            }
        }

        // Diagnostics
        if (data.TryGetProperty("diagnostics", out JsonElement diag) && diag.ValueKind == JsonValueKind.Object)
        {
            int errs = Int(diag, "errors") ?? 0;
            int warns = Int(diag, "warnings") ?? 0;
            if (errs > 0 || warns > 0)
            {
                sb.AppendLine().Append("Diagnostics (").Append(errs).Append(" errors, ").Append(warns).Append(" warnings):");
                AppendDiagnosticArray(sb, diag, "items", baseRoot);
                AppendDiagnosticArray(sb, diag, "diagnostics", baseRoot);
            }
        }

        return sb.ToString();
    }

    private static string FormatFindReferences(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        if (data.TryGetProperty("results", out JsonElement batch) && batch.ValueKind == JsonValueKind.Array)
        {
            sb.Append("references batch (").Append(batch.GetArrayLength()).Append(" symbols").Append(FormatTimingSuffix(envelope)).Append(')');
            foreach (JsonElement entry in batch.EnumerateArray())
            {
                sb.AppendLine();
                AppendSingleRefList(sb, "references", entry, null, baseRoot);
            }

            return sb.ToString().TrimEnd();
        }

        AppendSingleRefList(sb, "references", data, envelope, baseRoot);
        return sb.ToString().TrimEnd();
    }

    private static string FormatFindInvocations(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        if (data.TryGetProperty("results", out JsonElement batch) && batch.ValueKind == JsonValueKind.Array)
        {
            sb.Append("invocations batch (").Append(batch.GetArrayLength()).Append(" symbols").Append(FormatTimingSuffix(envelope)).Append(')');
            foreach (JsonElement entry in batch.EnumerateArray())
            {
                sb.AppendLine();
                AppendSingleRefList(sb, "invocations", entry, null, baseRoot);
            }

            return sb.ToString().TrimEnd();
        }

        AppendSingleRefList(sb, "invocations", data, envelope, baseRoot);
        return sb.ToString().TrimEnd();
    }

    private static string FormatFindImplementations(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string sym = ExtractSymbolDisplay(data);
        int total = Int(data, "total_matches") ?? 0;
        sb.Append("implementations ").Append(sym).Append(" (").Append(total).Append(" matches").Append(FormatTimingSuffix(envelope)).Append(')');
        if (data.TryGetProperty("matches", out JsonElement matches) && matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() > 0)
        {
            sb.Append(':');
            foreach (JsonElement m in matches.EnumerateArray())
            {
                string name = ShortSymbol(Str(m, "symbol_display") ?? Str(m, "display") ?? Str(m, "name")) ?? "?";
                string? kind = Str(m, "implementation_kind") ?? Str(m, "symbol_kind");
                string loc = FormatLoc(Str(m, "file_path"), Int(m, "line"), Int(m, "column"), baseRoot);
                sb.AppendLine().Append(loc);
                if (!string.IsNullOrWhiteSpace(kind))
                {
                    sb.Append(" [").Append(kind).Append(']');
                }

                sb.Append(' ').Append(name);
            }
        }

        return sb.ToString();
    }

    private static void AppendSingleRefList(StringBuilder sb, string label, JsonElement data, CommandEnvelope? envelope, string? baseRoot)
    {
        string sym = ExtractSymbolDisplay(data);
        int total = Int(data, "total_matches") ?? 0;
        bool trunc = Bool(data, "truncated") == true;
        sb.Append(label).Append(' ').Append(sym).Append(" (").Append(total).Append(" matches");
        if (trunc)
        {
            sb.Append(", truncated");
        }

        if (envelope is not null)
        {
            sb.Append(FormatTimingSuffix(envelope));
        }

        sb.Append(')');

        if (data.TryGetProperty("matches", out JsonElement matches) && matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() > 0)
        {
            sb.Append(':');
            foreach (JsonElement m in matches.EnumerateArray())
            {
                string loc = FormatLoc(Str(m, "file_path"), Int(m, "line"), Int(m, "column"), baseRoot);
                string? caller = ShortSymbol(Str(m, "caller") ?? Str(m, "enclosing_symbol"));
                bool isDecl = Bool(m, "is_declaration") == true;
                string? rawLine = Str(m, "line_text") ?? Str(m, "preview");
                if (string.IsNullOrWhiteSpace(rawLine))
                {
                    rawLine = ExtractMatchLineFromSnippet(Str(m, "snippet"), Int(m, "line"));
                }

                string clean = StripLeadingLineNumber(CleanOneLine(rawLine ?? string.Empty));
                sb.AppendLine().Append(loc);
                if (isDecl || !string.IsNullOrWhiteSpace(caller))
                {
                    sb.Append(" [");
                    if (isDecl)
                    {
                        sb.Append("decl");
                    }

                    if (!string.IsNullOrWhiteSpace(caller))
                    {
                        if (isDecl)
                        {
                            sb.Append(", ");
                        }

                        sb.Append(caller);
                    }

                    sb.Append(']');
                }

                if (!string.IsNullOrEmpty(clean))
                {
                    sb.Append(' ').Append(Truncate(clean, 130));
                }
            }
        }
    }

    private static string FormatCallHierarchy(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string sym = ExtractSymbolDisplay(data);
        int totalNodes = Int(data, "total_nodes") ?? 0;
        int totalEdges = Int(data, "total_edges") ?? 0;
        bool trunc = Bool(data, "truncated") == true;

        sb.Append("call_hierarchy ").Append(sym).Append(" (").Append(totalNodes).Append(" nodes, ").Append(totalEdges).Append(" edges");
        if (trunc)
        {
            sb.Append(", truncated");
        }

        sb.Append(FormatTimingSuffix(envelope)).Append(')');

        Dictionary<string, (string Display, string Loc, int Depth)> nodeMap = new(StringComparer.Ordinal);
        string? rootId = null;
        if (data.TryGetProperty("symbol", out JsonElement rootSym) && rootSym.ValueKind == JsonValueKind.Object)
        {
            rootId = Str(rootSym, "symbol_id");
        }

        if (data.TryGetProperty("nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement n in nodes.EnumerateArray())
            {
                string? id = Str(n, "symbol_id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string disp = ShortSymbol(Str(n, "symbol_display") ?? id) ?? id;
                string loc = FormatLoc(Str(n, "file_path"), Int(n, "line"), null, baseRoot);
                int depth = Int(n, "depth") ?? 0;
                nodeMap[id] = (disp, loc, depth);
                if (rootId is null && depth == 0)
                {
                    rootId = id;
                }
            }
        }

        if (data.TryGetProperty("edges", out JsonElement edges) && edges.ValueKind == JsonValueKind.Array && edges.GetArrayLength() > 0)
        {
            List<string> incoming = new();
            List<string> outgoing = new();
            List<string> other = new();

            foreach (JsonElement e in edges.EnumerateArray())
            {
                string fromId = Str(e, "from_symbol_id") ?? "?";
                string toId = Str(e, "to_symbol_id") ?? "?";
                string edgeLoc = FormatLoc(Str(e, "file_path"), Int(e, "line"), null, baseRoot);
                string fromDisp = nodeMap.TryGetValue(fromId, out var fn) ? fn.Display : ShortSymbol(fromId) ?? fromId;
                string toDisp = nodeMap.TryGetValue(toId, out var tn) ? tn.Display : ShortSymbol(toId) ?? toId;

                if (rootId is not null && string.Equals(toId, rootId, StringComparison.Ordinal))
                {
                    incoming.Add($"  <- {fromDisp} ({edgeLoc})");
                }
                else if (rootId is not null && string.Equals(fromId, rootId, StringComparison.Ordinal))
                {
                    outgoing.Add($"  -> {toDisp} ({edgeLoc})");
                }
                else
                {
                    other.Add($"  {fromDisp} -> {toDisp} ({edgeLoc})");
                }
            }

            if (incoming.Count > 0)
            {
                sb.AppendLine().Append("Incoming (").Append(incoming.Count).Append("):");
                foreach (string line in incoming.Distinct(StringComparer.Ordinal))
                {
                    sb.AppendLine().Append(line);
                }
            }

            if (outgoing.Count > 0)
            {
                sb.AppendLine().Append("Outgoing (").Append(outgoing.Count).Append("):");
                foreach (string line in outgoing.Distinct(StringComparer.Ordinal))
                {
                    sb.AppendLine().Append(line);
                }
            }

            if (other.Count > 0)
            {
                sb.AppendLine().Append("Edges (").Append(other.Count).Append("):");
                foreach (string line in other.Distinct(StringComparer.Ordinal))
                {
                    sb.AppendLine().Append(line);
                }
            }
        }

        return sb.ToString();
    }

    private static string FormatGoToDefinition(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string sym = ExtractSymbolDisplay(data);
        sb.Append("symbol ").Append(sym).Append(FormatTimingSuffix(envelope));

        if (data.TryGetProperty("definitions", out JsonElement defs) && defs.ValueKind == JsonValueKind.Array && defs.GetArrayLength() > 0)
        {
            foreach (JsonElement d in defs.EnumerateArray())
            {
                string loc = FormatLoc(Str(d, "file_path"), Int(d, "line"), Int(d, "column"), baseRoot);
                sb.AppendLine().Append("def: ").Append(loc);
                string? sig = Str(d, "signature") ?? Str(d, "symbol_display");
                if (!string.IsNullOrWhiteSpace(sig))
                {
                    sb.Append(" — ").Append(ShortSymbol(sig));
                }

                string? body = Str(d, "body") ?? Str(d, "source_text");
                if (!string.IsNullOrEmpty(body))
                {
                    sb.AppendLine().Append(body.TrimEnd('\r', '\n'));
                }
            }
        }

        return sb.ToString();
    }

    private static string FormatFindSymbol(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string file = Rel(Str(data, "file_path") ?? "?", baseRoot);
        int total = Int(data, "total_matches") ?? 0;
        sb.Append("find_symbol ").Append(file).Append(" (").Append(total).Append(" matches").Append(FormatTimingSuffix(envelope)).Append(')');
        if (data.TryGetProperty("matches", out JsonElement matches) && matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() > 0)
        {
            sb.Append(':');
            foreach (JsonElement m in matches.EnumerateArray())
            {
                int ln = Int(m, "line") ?? 0;
                int? col = Int(m, "column");
                string? kind = Str(m, "symbol_kind") ?? Str(m, "syntax_kind");
                string? disp = ShortSymbol(Str(m, "symbol_display") ?? Str(m, "name"));
                sb.AppendLine().Append(file).Append(':').Append(ln);
                if (col.HasValue)
                {
                    sb.Append(':').Append(col.Value);
                }

                if (!string.IsNullOrWhiteSpace(kind))
                {
                    sb.Append(" [").Append(kind).Append(']');
                }

                if (!string.IsNullOrWhiteSpace(disp))
                {
                    sb.Append(' ').Append(disp);
                }
            }
        }

        return sb.ToString();
    }

    private static string FormatFileOutline(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        string file = Rel(Str(data, "file_path") ?? "?", baseRoot);
        int? totalLines = Int(data, "total_lines");
        sb.Append("outline ").Append(file);
        if (totalLines.HasValue)
        {
            sb.Append(" (").Append(totalLines.Value).Append(" lines").Append(FormatTimingSuffix(envelope)).Append(')');
        }
        else
        {
            sb.Append(FormatTimingSuffix(envelope));
        }

        if (data.TryGetProperty("symbols", out JsonElement syms) && syms.ValueKind == JsonValueKind.Array)
        {
            AppendOutlineSymbols(sb, syms, 0);
        }
        else if (data.TryGetProperty("declarations", out JsonElement decls) && decls.ValueKind == JsonValueKind.Array)
        {
            AppendOutlineSymbols(sb, decls, 0);
        }

        return sb.ToString();
    }

    private static void AppendOutlineSymbols(StringBuilder sb, JsonElement items, int depth)
    {
        string indent = new(' ', depth * 2);
        foreach (JsonElement item in items.EnumerateArray())
        {
            string kind = Str(item, "kind") ?? Str(item, "symbol_kind") ?? "";
            string name = Str(item, "signature") ?? Str(item, "name") ?? "?";
            int? start = Int(item, "start_line") ?? Int(item, "line");
            int? end = Int(item, "end_line");
            sb.AppendLine().Append(indent);
            if (!string.IsNullOrWhiteSpace(kind))
            {
                sb.Append(kind).Append(' ');
            }

            sb.Append(name);
            if (start.HasValue)
            {
                sb.Append(" :").Append(start.Value);
                if (end.HasValue && end.Value != start.Value)
                {
                    sb.Append('-').Append(end.Value);
                }
            }

            if (item.TryGetProperty("members", out JsonElement members) && members.ValueKind == JsonValueKind.Array)
            {
                AppendOutlineSymbols(sb, members, depth + 1);
            }
            else if (item.TryGetProperty("children", out JsonElement children) && children.ValueKind == JsonValueKind.Array)
            {
                AppendOutlineSymbols(sb, children, depth + 1);
            }
        }
    }

    private static string FormatDiagSnapshot(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        int errors = Int(data, "errors") ?? 0;
        int warnings = Int(data, "warnings") ?? 0;
        int analyzedFiles = Int(data, "total_files") ?? 0;
        int analyzedProjects = Int(data, "analyzed_projects") ?? 0;
        if (data.TryGetProperty("summary", out JsonElement summary) && summary.ValueKind == JsonValueKind.Object)
        {
            analyzedProjects = Int(summary, "analyzed_projects") ?? analyzedProjects;
            analyzedFiles = Int(summary, "analyzed_files") ?? analyzedFiles;
            if (summary.TryGetProperty("diagnostics", out JsonElement sDiag) && sDiag.ValueKind == JsonValueKind.Object)
            {
                errors = Int(sDiag, "errors") ?? errors;
                warnings = Int(sDiag, "warnings") ?? warnings;
            }
        }

        string status = errors == 0 && warnings == 0 ? "clean" : $"{errors} errors, {warnings} warnings";
        sb.Append("diag (").Append(status).Append(", ").Append(analyzedProjects).Append(" proj, ").Append(analyzedFiles).Append(" files")
            .Append(FormatTimingSuffix(envelope)).Append(')');

        int emitted = 0;
        if (data.TryGetProperty("diagnostics", out JsonElement diags) && diags.ValueKind == JsonValueKind.Array && diags.GetArrayLength() > 0)
        {
            emitted += AppendDiagnosticList(sb, diags, baseRoot, maxItems: 60);
        }
        else if (data.TryGetProperty("top_diagnostics", out JsonElement topDiags) && topDiags.ValueKind == JsonValueKind.Array && topDiags.GetArrayLength() > 0)
        {
            emitted += AppendDiagnosticList(sb, topDiags, baseRoot, maxItems: 60);
        }

        if (emitted == 0 && (errors > 0 || warnings > 0) &&
            data.TryGetProperty("files", out JsonElement files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in files.EnumerateArray())
            {
                if (f.TryGetProperty("diagnostics", out JsonElement fDiags) && fDiags.ValueKind == JsonValueKind.Array)
                {
                    emitted += AppendDiagnosticList(sb, fDiags, baseRoot, maxItems: 60 - emitted);
                    if (emitted >= 60)
                    {
                        break;
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static string FormatEditTransaction(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        int ops = Int(data, "succeeded_operations") ?? Int(data, "operation_count") ?? 0;
        int totalOps = Int(data, "total_operations") ?? ops;
        int wroteFiles = Int(data, "wrote_file_count") ?? 0;
        int changedLines = Int(data, "changed_line_count") ?? 0;
        bool formatted = Bool(data, "format") == true;
        bool apply = Bool(data, "apply_changes") != false;

        sb.Append("edit.transaction ").Append(apply ? "ok" : "dry-run")
            .Append(" (").Append(ops).Append('/').Append(totalOps).Append(" ops, ")
            .Append(wroteFiles).Append(" files, ").Append(changedLines).Append(" changed lines");
        if (formatted)
        {
            sb.Append(", formatted");
        }

        if (data.TryGetProperty("diagnostics_after_edit", out JsonElement diag) && diag.ValueKind == JsonValueKind.Object)
        {
            int errs = Int(diag, "errors") ?? 0;
            int warns = Int(diag, "warnings") ?? 0;
            sb.Append(", diag: ").Append(errs == 0 && warns == 0 ? "clean" : $"{errs} errors, {warns} warnings");
        }

        sb.Append(FormatTimingSuffix(envelope)).Append(')');

        if (data.TryGetProperty("files", out JsonElement files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in files.EnumerateArray())
            {
                string fp = Rel(Str(f, "file_path") ?? "?", baseRoot);
                bool created = Bool(f, "created") == true;
                int cl = Int(f, "changed_line_count") ?? 0;
                string? sha = Str(f, "current_sha256");
                sb.AppendLine().Append("  - ").Append(fp);
                if (created)
                {
                    sb.Append(" [created]");
                }

                sb.Append(" (").Append(cl).Append(" lines");
                if (!string.IsNullOrWhiteSpace(sha))
                {
                    sb.Append(", sha256=").Append(sha);
                }

                sb.Append(')');
            }
        }

        AppendInlineDiagnostics(sb, data, "diagnostics_after_edit", baseRoot);
        return sb.ToString();
    }

    private static string FormatEditRefactoring(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        if (data.TryGetProperty("available_refactorings", out JsonElement avail) && avail.ValueKind == JsonValueKind.Array &&
            Bool(data, "applied") != true && Bool(data, "wrote_files") != true)
        {
            StringBuilder sb = new();
            sb.Append("edit.apply_refactoring discovery (").Append(avail.GetArrayLength()).Append(" available").Append(FormatTimingSuffix(envelope)).Append("):");
            foreach (JsonElement r in avail.EnumerateArray())
            {
                string? title = Str(r, "title") ?? Str(r, "name");
                string? provider = Str(r, "provider");
                sb.AppendLine().Append("  - ").Append(title ?? r.GetRawText());
                if (!string.IsNullOrWhiteSpace(provider))
                {
                    sb.Append(" [").Append(provider).Append(']');
                }
            }

            return sb.ToString();
        }

        return FormatEditGeneric("edit.apply_refactoring", data, envelope, baseRoot);
    }

    private static string FormatEditGeneric(string commandId, JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        StringBuilder sb = new();
        bool applied = Bool(data, "apply_changes") ?? Bool(data, "applied") ?? Bool(data, "wrote_files") ?? true;
        int changedFiles = Int(data, "changed_file_count") ?? Int(data, "wrote_file_count") ?? 0;
        if (changedFiles == 0 && data.TryGetProperty("changed_files", out JsonElement cf) && cf.ValueKind == JsonValueKind.Array)
        {
            changedFiles = cf.GetArrayLength();
        }

        sb.Append(commandId).Append(' ').Append(applied ? "ok" : "dry-run")
            .Append(" (").Append(changedFiles).Append(" files").Append(FormatTimingSuffix(envelope)).Append(')');

        if (data.TryGetProperty("changed_files", out JsonElement files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in files.EnumerateArray())
            {
                string fp = f.ValueKind == JsonValueKind.String
                    ? Rel(f.GetString()!, baseRoot)
                    : Rel(Str(f, "file_path") ?? "?", baseRoot);
                sb.AppendLine().Append("  - ").Append(fp);
            }
        }
        else if (Str(data, "file_path") is { } singleFile)
        {
            sb.AppendLine().Append("  - ").Append(Rel(singleFile, baseRoot));
        }

        AppendInlineDiagnostics(sb, data, "diagnostics_after_edit", baseRoot);
        return sb.ToString();
    }

    private static string FormatDaemonList(JsonElement data, CommandEnvelope envelope)
    {
        StringBuilder sb = new();
        int active = Int(data, "active_count") ?? 0;
        sb.Append("daemon.list (active=").Append(active).Append(FormatTimingSuffix(envelope)).Append(')');
        if (data.TryGetProperty("hosts", out JsonElement hosts) && hosts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement h in hosts.EnumerateArray())
            {
                sb.AppendLine().Append("  - pid=").Append(Int(h, "daemon_pid") ?? 0)
                    .Append(" mem=").Append(Double(h, "memory_mb")?.ToString("F0", CultureInfo.InvariantCulture) ?? "?").Append("MB")
                    .Append(" idle=").Append(Double(h, "idle_seconds")?.ToString("F1", CultureInfo.InvariantCulture) ?? "?").Append("s")
                    .Append(" root=").Append(Str(h, "repo_root") ?? "?");
            }
        }

        return sb.ToString();
    }

    private static string FormatDaemonStop(JsonElement data, CommandEnvelope envelope)
    {
        bool stopped = Bool(data, "stopped") ?? true;
        string? root = Str(data, "repo_root");
        return $"daemon.stop (stopped={stopped}{(string.IsNullOrWhiteSpace(root) ? string.Empty : $", root={root}")}{FormatTimingSuffix(envelope)})";
    }

    private static string FormatWorkspacePreload(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        string path = Rel(Str(data, "resolved_workspace_path") ?? Str(data, "requested_workspace_path") ?? "?", baseRoot);
        string kind = Str(data, "workspace_kind") ?? "?";
        int projects = Int(data, "projects_loaded") ?? 0;
        int docs = Int(data, "documents_loaded") ?? 0;
        string? handle = Str(data, "workspace_handle");
        string? warmupState = Str(data, "warmup_state");
        int overlayDocs = data.TryGetProperty("overlay_index", out JsonElement ov) && ov.ValueKind == JsonValueKind.Object
            ? Int(ov, "indexed_documents") ?? 0
            : 0;
        StringBuilder sb = new();
        sb.Append("workspace.preload ok — ").Append(path).Append(" [").Append(kind).Append("] (")
            .Append(projects).Append(" proj, ").Append(docs).Append(" docs");
        if (overlayDocs > 0)
        {
            sb.Append(", overlay=").Append(overlayDocs);
        }

        if (!string.IsNullOrWhiteSpace(warmupState))
        {
            sb.Append(", warmup=").Append(warmupState);
        }

        if (!string.IsNullOrWhiteSpace(handle))
        {
            sb.Append(", handle=").Append(handle);
        }

        sb.Append(FormatTimingSuffix(envelope)).Append(')');
        return sb.ToString();
    }

    private static string FormatWorkspaceStatus(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        string path = Rel(Str(data, "resolved_workspace_path") ?? "?", baseRoot);
        string kind = Str(data, "workspace_kind") ?? "?";
        int projects = Int(data, "projects_loaded") ?? 0;
        int docs = Int(data, "documents_loaded") ?? 0;
        bool dirty = Bool(data, "dirty") == true;
        string? warmupPhase = data.TryGetProperty("warmup", out JsonElement w) && w.ValueKind == JsonValueKind.Object
            ? $"{Str(w, "state") ?? "?"}/{Str(w, "phase") ?? "?"} ({Int(w, "projects_warmed") ?? 0}/{Int(w, "projects_total") ?? projects})"
            : Str(data, "warmup_state");
        StringBuilder sb = new();
        sb.Append("workspace.status — ").Append(path).Append(" [").Append(kind).Append("] (")
            .Append(projects).Append(" proj, ").Append(docs).Append(" docs, ")
            .Append(dirty ? "dirty" : "clean");
        if (!string.IsNullOrWhiteSpace(warmupPhase))
        {
            sb.Append(", warmup=").Append(warmupPhase);
        }

        sb.Append(FormatTimingSuffix(envelope)).Append(')');
        return sb.ToString();
    }

    private static string FormatWorkspaceRefresh(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        string action = Str(data, "refresh_action") ?? "none";
        bool dirtyAfter = Bool(data, "dirty_after") == true;
        string path = Rel(Str(data, "resolved_workspace_path") ?? "?", baseRoot);
        return $"workspace.refresh {action} — {path} ({(dirtyAfter ? "dirty" : "clean")}{FormatTimingSuffix(envelope)})";
    }

    private static string FormatWorkspaceList(JsonElement data, CommandEnvelope envelope, string? baseRoot)
    {
        int count = Int(data, "count") ?? 0;
        StringBuilder sb = new();
        sb.Append("workspace.list (").Append(count).Append(" loaded").Append(FormatTimingSuffix(envelope)).Append(')');
        if (data.TryGetProperty("workspaces", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement ws in list.EnumerateArray())
            {
                string path = Rel(Str(ws, "resolved_workspace_path") ?? "?", baseRoot);
                string handle = Str(ws, "workspace_handle") ?? "?";
                int projs = Int(ws, "projects_loaded") ?? 0;
                int docs = Int(ws, "documents_loaded") ?? 0;
                sb.AppendLine().Append("  - ").Append(handle).Append(' ').Append(path)
                    .Append(" (").Append(projs).Append(" proj, ").Append(docs).Append(" docs)");
            }
        }

        return sb.ToString();
    }

    private static string FormatWorkspaceClose(JsonElement data, CommandEnvelope envelope)
    {
        bool closed = Bool(data, "closed") ?? true;
        string? handle = Str(data, "workspace_handle");
        return $"workspace.close (closed={closed}{(string.IsNullOrWhiteSpace(handle) ? string.Empty : $", handle={handle}")}{FormatTimingSuffix(envelope)})";
    }

    private static string FormatCompactFallback(CommandEnvelope envelope, JsonElement data, JsonSerializerOptions jsonOptions)
    {
        string raw = JsonSerializer.Serialize(data, jsonOptions);
        return $"{envelope.CommandId} ok{FormatTimingSuffix(envelope)}\n{raw}";
    }

    private static void AppendInlineDiagnostics(StringBuilder sb, JsonElement data, string propertyName, string? baseRoot)
    {
        if (!data.TryGetProperty(propertyName, out JsonElement diag) || diag.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (diag.TryGetProperty("diagnostics", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
        {
            AppendDiagnosticList(sb, arr, baseRoot, maxItems: 30);
        }
    }

    private static void AppendDiagnosticArray(StringBuilder sb, JsonElement obj, string propName, string? baseRoot)
    {
        if (obj.TryGetProperty(propName, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
        {
            AppendDiagnosticList(sb, arr, baseRoot, maxItems: 20);
        }
    }

    private static int AppendDiagnosticList(StringBuilder sb, JsonElement arr, string? baseRoot, int maxItems)
    {
        int count = 0;
        foreach (JsonElement d in arr.EnumerateArray())
        {
            if (count >= maxItems)
            {
                sb.AppendLine().Append("  ... (+").Append(arr.GetArrayLength() - count).Append(" more diagnostics)");
                break;
            }

            string sev = (Str(d, "severity") ?? "info").ToLowerInvariant();
            string id = Str(d, "id") ?? Str(d, "code") ?? "";
            string msg = CleanOneLine(Str(d, "message") ?? "");
            string fp = Rel(Str(d, "file_path") ?? Str(d, "path") ?? "?", baseRoot);
            int? ln = Int(d, "line") ?? Int(d, "start_line");
            int? col = Int(d, "column") ?? Int(d, "start_column");

            sb.AppendLine().Append(fp);
            if (ln.HasValue)
            {
                sb.Append('(').Append(ln.Value);
                if (col.HasValue)
                {
                    sb.Append(',').Append(col.Value);
                }

                sb.Append(')');
            }

            sb.Append(": ").Append(sev);
            if (!string.IsNullOrWhiteSpace(id))
            {
                sb.Append(' ').Append(id);
            }

            sb.Append(": ").Append(msg);
            count++;
        }

        return count;
    }

    private static string FormatPatternsLabel(JsonElement data)
    {
        if (data.TryGetProperty("query", out JsonElement q) && q.ValueKind == JsonValueKind.Object)
        {
            if (q.TryGetProperty("patterns", out JsonElement pats) && pats.ValueKind == JsonValueKind.Array)
            {
                List<string> list = new();
                foreach (JsonElement p in pats.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String)
                    {
                        list.Add($"\"{p.GetString()}\"");
                    }
                }

                if (list.Count > 0)
                {
                    return string.Join(" | ", list);
                }
            }

            if (Str(q, "pattern") is { } single)
            {
                return $"\"{single}\"";
            }
        }

        return "";
    }

    private static string ExtractSymbolDisplay(JsonElement data)
    {
        if (data.TryGetProperty("symbol", out JsonElement sym))
        {
            if (sym.ValueKind == JsonValueKind.Object)
            {
                return ShortSymbol(Str(sym, "symbol_display") ?? Str(sym, "name")) ?? "?";
            }

            if (sym.ValueKind == JsonValueKind.String)
            {
                return ShortSymbol(sym.GetString()) ?? "?";
            }
        }

        if (data.TryGetProperty("query", out JsonElement q) && q.ValueKind == JsonValueKind.Object &&
            Str(q, "symbol") is { } qSym)
        {
            return ShortSymbol(qSym) ?? qSym;
        }

        return "?";
    }

    private static string? ShortSymbol(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string s = raw.Trim();
        // Keep parameter lists concise only if excessively long (>120 chars)
        if (s.Length > 120)
        {
            int paren = s.IndexOf('(', StringComparison.Ordinal);
            if (paren > 0)
            {
                return s[..paren] + "(...)";
            }
        }

        return s;
    }

    private static string ShortSource(string? source)
        => source switch
        {
            "workspace_overlay_index" => "overlay",
            "hot_text_index" => "hot-text",
            "hot_workspace" => "hot-ws",
            _ => source ?? string.Empty,
        };

    private static string FormatTimingSuffix(CommandEnvelope envelope)
    {
        if (envelope.Transport?.Timings?.TotalMs is { } ms)
        {
            return ms < 1000
                ? $", {ms:F0}ms"
                : $", {ms / 1000.0:F2}s";
        }

        return string.Empty;
    }

    private static string? ResolveBaseRoot(JsonElement requestInput, CommandEnvelope envelope)
    {
        if (requestInput.ValueKind == JsonValueKind.Object)
        {
            string? wp = Str(requestInput, "workspace_path") ?? Str(requestInput, "repo_root");
            if (!string.IsNullOrWhiteSpace(wp))
            {
                string full = Path.GetFullPath(wp);
                return Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            }
        }

        _ = envelope;
        return null;
    }

    private static string Rel(string path, string? baseRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "?";
        }

        string normalized = path.Replace('\\', '/');
        if (!string.IsNullOrWhiteSpace(baseRoot))
        {
            string rootNorm = baseRoot.Replace('\\', '/').TrimEnd('/') + "/";
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (normalized.StartsWith(rootNorm, cmp))
            {
                return normalized[rootNorm.Length..];
            }
        }

        return normalized;
    }

    private static string FormatLoc(string? filePath, int? line, int? col, string? baseRoot)
    {
        string f = Rel(filePath ?? "?", baseRoot);
        if (!line.HasValue)
        {
            return f;
        }

        return col.HasValue && col.Value > 0
            ? $"{f}:{line.Value}:{col.Value}"
            : $"{f}:{line.Value}";
    }

    private static string? ExtractMatchLineFromSnippet(string? snippet, int? targetLine)
    {
        if (string.IsNullOrWhiteSpace(snippet))
        {
            return null;
        }

        string[] lines = snippet.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (targetLine.HasValue)
        {
            string prefix = targetLine.Value.ToString(CultureInfo.InvariantCulture) + ":";
            foreach (string l in lines)
            {
                if (l.TrimStart().StartsWith(prefix, StringComparison.Ordinal))
                {
                    return l;
                }
            }
        }

        return lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
    }

    private static string StripLeadingLineNumber(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        int i = 0;
        while (i < text.Length && char.IsDigit(text[i]))
        {
            i++;
        }

        if (i > 0 && i < text.Length && text[i] == ':')
        {
            return text[(i + 1)..].Trim();
        }

        return text;
    }

    private static string CleanOneLine(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        return s.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string Truncate(string s, int maxLen)
        => s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";

    private static string? Str(JsonElement obj, string prop)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? Int(JsonElement obj, string prop)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : null;

    private static double? Double(JsonElement obj, string prop)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)
            ? v
            : null;

    private static bool? Bool(JsonElement obj, string prop)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out JsonElement el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : null;
}
