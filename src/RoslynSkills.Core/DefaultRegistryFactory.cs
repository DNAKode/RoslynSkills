using RoslynSkills.Contracts;
using RoslynSkills.Core.Commands;

namespace RoslynSkills.Core;

public static class DefaultRegistryFactory
{
    public static ICommandRegistry Create()
    {
        IAgentCommand[] commands =
        {
            new PingCommand(),
            new FindSymbolCommand(),
            new FindSymbolBatchCommand(),
            new GoToDefinitionCommand(),
            new FindReferencesCommand(),
            new FindInvocationsCommand(),
            new CallHierarchyCommand(),
            new CallPathCommand(),
            new CfgCommand(),
            new DataflowSliceCommand(),
            new UnusedPrivateSymbolsCommand(),
            new DependencyViolationsCommand(),
            new ImpactSliceCommand(),
            new OverrideCoverageCommand(),
            new AsyncRiskScanCommand(),
            new FindImplementationsCommand(),
            new FindOverridesCommand(),
            new SymbolEnvelopeCommand(),
            new SymbolContextCommand(),
            new FileOutlineCommand(),
            new MemberSourceCommand(),
            new ReadWindowCommand(),
            new SearchTextCommand(),
            new ChangedFilesCommand(),
            new CallChainSliceCommand(),
            new DependencySliceCommand(),
            new QueryBatchCommand(),
            new GetFileDiagnosticsCommand(),
            new GetAfterEditDiagnosticsCommand(),
            new GetSolutionSnapshotCommand(),
            new GetWorkspaceSnapshotCommand(),
            new DiagnosticsDiffCommand(),
            new RenameSymbolCommand(),
            new ChangeSignatureCommand(),
            new AddMemberCommand(),
            new ReplaceMemberBodyCommand(),
            new UpdateUsingsCommand(),
            new ApplyCodeFixCommand(),
            new ApplyRefactoringCommand(),
            new FormatDocumentCommand(),
            new CreateFileCommand(),
            new ReplaceTextCommand(),
            new ReplaceInMemberCommand(),
            new InsertTextCommand(),
            new BatchExactEditCommand(),
            new EditTransactionCommand(),
            new EditClaimCommand(),
            new ProposeFromDiagnosticsCommand(),
            new ApplyRepairPlanCommand(),
            new WorkspacePreloadCommand(),
            new WorkspaceStatusCommand(),
            new WorkspaceRefreshCommand(),
            new WorkspaceCloseCommand(),
            new WorkspaceListCommand(),
            new SessionOpenCommand(),
            new SessionSetContentCommand(),
            new SessionApplyTextEditsCommand(),
            new SessionApplyAndCommitCommand(),
            new SessionGetDiagnosticsCommand(),
            new SessionStatusCommand(),
            new SessionDiffCommand(),
            new SessionCommitCommand(),
            new SessionCloseCommand(),
        };

        return new CommandRegistry(commands);
    }
}

