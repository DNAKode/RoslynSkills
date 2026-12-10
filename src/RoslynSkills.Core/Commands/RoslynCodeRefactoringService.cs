using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using RoslynSkills.Contracts;
using System.Collections.Immutable;
using System.Composition.Hosting;
using System.Reflection;

namespace RoslynSkills.Core.Commands;

internal sealed record RoslynRefactoringCandidate(
    string Title,
    string ProviderName,
    string? EquivalenceKey,
    CodeActionPriority Priority,
    string? ParentTitle,
    CodeAction Action)
{
    public object ToMetadata() => new
    {
        title = Title,
        provider = ProviderName,
        equivalence_key = EquivalenceKey,
        priority = Priority.ToString(),
        parent_title = ParentTitle,
    };
}

/// <summary>
/// Discovers and invokes Roslyn's built-in headless C# <see cref="CodeRefactoringProvider"/>s from
/// <c>Microsoft.CodeAnalysis.Features</c> and <c>Microsoft.CodeAnalysis.CSharp.Features</c>.
/// </summary>
internal static class RoslynCodeRefactoringService
{
    // Providers that require interactive Visual Studio UI dialog services (I...OptionsService) or
    // project/package mutation, or are superseded by dedicated RoslynSkills commands.
    private static readonly HashSet<string> ExcludedProviderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ChangeSignature",
        "ChangeSignatureCodeRefactoringProvider",
        "ExtractInterface",
        "ExtractInterfaceCodeRefactoringProvider",
        "ExtractClass",
        "CSharpExtractClass",
        "CSharpExtractClassCodeRefactoringProvider",
        "PullMemberUp",
        "CSharpPullMemberUp",
        "CSharpPullMemberUpCodeRefactoringProvider",
        "MoveToNamespace",
        "MoveToNamespaceCodeActionProvider",
        "MoveStaticMembers",
        "CSharpMoveStaticMembers",
        "CSharpMoveStaticMembersRefactoringProvider",
        "AddPackage",
        "AddMissingReference",
        "AddMissingImports",
        "CSharpAddMissingImports",
        "CSharpAddMissingImportsRefactoringProvider",
    };

    private static readonly Lazy<RefactoringProviderCatalog> Catalog = new(LoadProviderCatalog, LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<string> ListRegisteredProviderNames()
        => Catalog.Value.Providers.Select(p => p.Name).ToArray();

    public static Task<(Document Document, IDisposable? OwnedWorkspace)> PrepareDocumentAsync(
        CommandFileAnalysis analysis,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (analysis.Document is not null)
        {
            return Task.FromResult<(Document, IDisposable?)>((analysis.Document, null));
        }

        // Ad-hoc fallback for standalone .cs files without a project/solution.
        AdhocWorkspace workspace = new(MefHostServices.DefaultHost);
        try
        {
            ProjectId projectId = ProjectId.CreateNewId();
            DocumentId documentId = DocumentId.CreateNewId(projectId);
            ProjectInfo projectInfo = ProjectInfo.Create(
                id: projectId,
                version: VersionStamp.Create(),
                name: "RoslynSkills.AdHocRefactoring",
                assemblyName: "RoslynSkills.AdHocRefactoring",
                language: analysis.Language,
                parseOptions: analysis.SyntaxTree.Options,
                compilationOptions: analysis.Compilation.Options,
                metadataReferences: analysis.Compilation.References);

            Solution solution = workspace.CurrentSolution
                .AddProject(projectInfo)
                .AddDocument(
                    DocumentInfo.Create(
                        id: documentId,
                        name: Path.GetFileName(analysis.FilePath),
                        loader: TextLoader.From(TextAndVersion.Create(analysis.SourceText, VersionStamp.Create(), analysis.FilePath)),
                        filePath: analysis.FilePath));

            Document document = solution.GetDocument(documentId)!;
            return Task.FromResult<(Document, IDisposable?)>((document, workspace));
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    public static async Task<IReadOnlyList<RoslynRefactoringCandidate>> GetRefactoringsAsync(
        Document document,
        TextSpan span,
        string? providerFilter,
        CancellationToken cancellationToken)
    {
        List<RoslynRefactoringCandidate> candidates = new();
        HashSet<(string Provider, string Title)> seen = new(ProviderTitleComparer.Instance);

        foreach (RegisteredRefactoringProvider registered in Catalog.Value.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(providerFilter) &&
                !MatchesProviderFilter(registered.Name, registered.TypeName, providerFilter))
            {
                continue;
            }

            List<CodeAction> registeredActions = new();
            CodeRefactoringContext context = new(
                document,
                span,
                action => registeredActions.Add(action),
                cancellationToken);

            try
            {
                await registered.Provider.ComputeRefactoringsAsync(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Individual providers that depend on optional VS host services must not block remaining providers.
                continue;
            }

            foreach (CodeAction rawAction in registeredActions)
            {
                foreach ((CodeAction leaf, string? parentTitle) in FlattenCodeActions(rawAction, parentTitle: null))
                {
                    if (!IsEligibleAction(leaf))
                    {
                        continue;
                    }

                    if (!seen.Add((registered.Name, leaf.Title)))
                    {
                        continue;
                    }

                    candidates.Add(new RoslynRefactoringCandidate(
                        Title: leaf.Title,
                        ProviderName: registered.Name,
                        EquivalenceKey: leaf.EquivalenceKey,
                        Priority: leaf.Priority,
                        ParentTitle: parentTitle,
                        Action: leaf));
                }
            }
        }

        return candidates;
    }

    public static async Task<RoslynCodeFixApplyOutcome> ApplyRefactoringAsync(
        RoslynRefactoringCandidate candidate,
        Solution initialSolution,
        bool formatChangedSpans,
        CancellationToken cancellationToken)
    {
        ImmutableArray<CodeActionOperation> operations;
        try
        {
            operations = await candidate.Action.GetOperationsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RoslynCodeFixApplyOutcome(
                Ok: false,
                EditPlan: null,
                AddedFiles: Array.Empty<AddedSolutionFile>(),
                Error: new CommandError(
                    "refactoring_failed",
                    $"Roslyn refactoring '{candidate.Title}' ({candidate.ProviderName}) failed while computing operations: {ex.Message}"));
        }

        ApplyChangesOperation? applyChanges = operations.OfType<ApplyChangesOperation>().FirstOrDefault();
        if (applyChanges is null)
        {
            return new RoslynCodeFixApplyOutcome(
                Ok: false,
                EditPlan: null,
                AddedFiles: Array.Empty<AddedSolutionFile>(),
                Error: new CommandError(
                    "unsupported_refactoring_operation",
                    $"Roslyn refactoring '{candidate.Title}' ({candidate.ProviderName}) did not produce a solution-change operation (it may require an interactive IDE UI)."));
        }

        Solution editedSolution = applyChanges.ChangedSolution;
        SolutionEditPlan editPlan = await SolutionEditSupport.FinalizeSolutionChangesAsync(
                initialSolution,
                editedSolution,
                explicitFormatSpans: null,
                formatChangedSpans: formatChangedSpans,
                cancellationToken)
            .ConfigureAwait(false);

        List<AddedSolutionFile> addedFiles = new();
        SolutionChanges solutionChanges = editedSolution.GetChanges(initialSolution);
        foreach (ProjectChanges projectChanges in solutionChanges.GetProjectChanges())
        {
            foreach (DocumentId addedDocId in projectChanges.GetAddedDocuments())
            {
                Document? addedDoc = editedSolution.GetDocument(addedDocId);
                if (addedDoc is null || string.IsNullOrWhiteSpace(addedDoc.FilePath))
                {
                    continue;
                }

                Document finalAddedDoc = formatChangedSpans
                    ? await FormatWholeNewDocumentAsync(addedDoc, cancellationToken).ConfigureAwait(false)
                    : addedDoc;

                SourceText addedText = await finalAddedDoc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                addedFiles.Add(new AddedSolutionFile(
                    FilePath: Path.GetFullPath(finalAddedDoc.FilePath!),
                    DocumentId: addedDocId,
                    Text: addedText.ToString()));
            }
        }

        return new RoslynCodeFixApplyOutcome(
            Ok: true,
            EditPlan: editPlan,
            AddedFiles: addedFiles,
            Error: null);
    }

    private static async Task<Document> FormatWholeNewDocumentAsync(Document document, CancellationToken cancellationToken)
    {
        try
        {
#pragma warning disable CS0618
            Microsoft.CodeAnalysis.Options.OptionSet options = await document.GetOptionsAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CS0618
            return await Microsoft.CodeAnalysis.Formatting.Formatter
                .FormatAsync(document, options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return document;
        }
    }

    private static bool MatchesProviderFilter(string providerName, string typeName, string filter)
        => string.Equals(providerName, filter, StringComparison.OrdinalIgnoreCase) ||
           providerName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
           typeName.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(CodeAction Action, string? ParentTitle)> FlattenCodeActions(CodeAction action, string? parentTitle)
    {
        if (!action.NestedActions.IsDefaultOrEmpty)
        {
            string? nextParent = string.IsNullOrWhiteSpace(action.Title) ? parentTitle : action.Title;
            foreach (CodeAction child in action.NestedActions)
            {
                foreach ((CodeAction leaf, string? leafParent) in FlattenCodeActions(child, nextParent))
                {
                    yield return (leaf, leafParent);
                }
            }

            yield break;
        }

        yield return (action, parentTitle);
    }

    private static bool IsEligibleAction(CodeAction action)
    {
        if (string.IsNullOrWhiteSpace(action.Title))
        {
            return false;
        }

        // Skip actions that require interactive IDE dialogs or external package management.
        if (action.Title.StartsWith("Install package", StringComparison.OrdinalIgnoreCase) ||
            action.Title.StartsWith("Find and install", StringComparison.OrdinalIgnoreCase) ||
            action.Title.StartsWith("Add reference to", StringComparison.OrdinalIgnoreCase) ||
            action.Title.StartsWith("Add project reference", StringComparison.OrdinalIgnoreCase) ||
            action.Title.Contains("...", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static RefactoringProviderCatalog LoadProviderCatalog()
    {
        ContainerConfiguration configuration = new ContainerConfiguration()
            .WithAssemblies(MSBuildMefHostServices.DefaultAssemblies);
        CompositionHost container = configuration.CreateContainer();

        List<RegisteredRefactoringProvider> providers = new();
        HashSet<Type> seenTypes = new();

        foreach (CodeRefactoringProvider provider in container.GetExports<CodeRefactoringProvider>())
        {
            Type providerType = provider.GetType();
            if (!seenTypes.Add(providerType))
            {
                continue;
            }

            ExportCodeRefactoringProviderAttribute? exportAttribute = providerType.GetCustomAttribute<ExportCodeRefactoringProviderAttribute>();
            if (exportAttribute is null || !exportAttribute.Languages.Contains(LanguageNames.CSharp, StringComparer.Ordinal))
            {
                continue;
            }

            string providerName = string.IsNullOrWhiteSpace(exportAttribute.Name)
                ? providerType.Name
                : exportAttribute.Name;
            if (ExcludedProviderNames.Contains(providerName) || ExcludedProviderNames.Contains(providerType.Name))
            {
                continue;
            }

            providers.Add(new RegisteredRefactoringProvider(provider, providerName, providerType.Name));
        }

        providers.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return new RefactoringProviderCatalog(container, providers.ToArray());
    }

    private sealed record RegisteredRefactoringProvider(
        CodeRefactoringProvider Provider,
        string Name,
        string TypeName);

    private sealed record RefactoringProviderCatalog(
        CompositionHost Container,
        IReadOnlyList<RegisteredRefactoringProvider> Providers);

    private sealed class ProviderTitleComparer : IEqualityComparer<(string Provider, string Title)>
    {
        public static readonly ProviderTitleComparer Instance = new();

        public bool Equals((string Provider, string Title) x, (string Provider, string Title) y)
            => string.Equals(x.Provider, y.Provider, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(x.Title, y.Title, StringComparison.Ordinal);

        public int GetHashCode((string Provider, string Title) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider),
                StringComparer.Ordinal.GetHashCode(obj.Title));
    }
}
