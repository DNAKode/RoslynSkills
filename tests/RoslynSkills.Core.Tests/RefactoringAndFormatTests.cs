using RoslynSkills.Contracts;
using RoslynSkills.Core;
using RoslynSkills.Core.Commands;
using System.Text.Json;
using Xunit;

namespace RoslynSkills.Core.Tests;

public sealed class RefactoringAndFormatTests
{
    private static JsonElement ToJson(object payload)
        => JsonSerializer.SerializeToElement(payload);

    [Fact]
    public void RefactoringService_DiscoversHeadlessProviders_AndExcludesInteractiveDialogProviders()
    {
        IReadOnlyList<string> providers = RoslynCodeRefactoringService.ListRegisteredProviderNames();
        Assert.True(providers.Count >= 40, $"Expected >= 40 headless C# refactoring providers, got {providers.Count}.");
        Assert.DoesNotContain(providers, p => p.Contains("ExtractInterface", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(providers, p => p.Contains("ChangeSignature", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ApplyRefactoring_ExtractMethod_BySelectionText_DiscoversAndApplies()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-ref-extract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "Calculator.cs");
        try
        {
            await File.WriteAllTextAsync(
                filePath,
                """
                namespace Demo;

                public sealed class Calculator
                {
                    public int Compute(int a, int b)
                    {
                        int sum = a + b;
                        int doubled = sum * 2;
                        return doubled;
                    }
                }
                """);

            ApplyRefactoringCommand cmd = new();

            // 1. Discover offered refactorings via selection_text (no raw character offsets).
            CommandExecutionResult discover = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    member_name = "Compute",
                    selection_text = "int sum = a + b;\n        int doubled = sum * 2;",
                    apply = false,
                }),
                CancellationToken.None);

            Assert.True(discover.Ok, string.Join("; ", discover.Errors.Select(e => e.Message)));
            JsonElement discoverJson = ToJson(discover.Data!);
            JsonElement offered = discoverJson.GetProperty("offered_refactorings");
            Assert.True(offered.GetArrayLength() > 0, "Expected at least one refactoring offered.");
            bool hasExtractMethod = offered.EnumerateArray()
                .Any(item => (item.GetProperty("title").GetString() ?? string.Empty).Contains("Extract method", StringComparison.OrdinalIgnoreCase));
            Assert.True(hasExtractMethod, $"Expected 'Extract method' in offered refactorings: {offered.GetRawText()}");

            // 2. Apply Extract method.
            CommandExecutionResult applyResult = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    member_name = "Compute",
                    selection_text = "int sum = a + b;\n        int doubled = sum * 2;",
                    refactoring_title = "Extract method",
                    apply = true,
                    abort_on_new_errors = true,
                }),
                CancellationToken.None);

            Assert.True(applyResult.Ok, string.Join("; ", applyResult.Errors.Select(e => e.Message)));
            JsonElement applyJson = ToJson(applyResult.Data!);
            Assert.True(applyJson.GetProperty("wrote_file").GetBoolean());
            Assert.Equal(0, applyJson.GetProperty("diagnostics_after_edit").GetProperty("errors").GetInt32());

            string updated = await File.ReadAllTextAsync(filePath);
            Assert.Contains("NewMethod(", updated);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplyRefactoring_EncapsulateField_ByLineColumn_AppliesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-ref-encap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "Account.cs");
        try
        {
            await File.WriteAllTextAsync(
                filePath,
                """
                namespace Demo;

                public sealed class Account
                {
                    private int _balance;

                    public void Deposit(int amount) => _balance += amount;
                }
                """);

            ApplyRefactoringCommand cmd = new();
            CommandExecutionResult result = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    selection_text = "_balance",
                    occurrence = 1,
                    refactoring_title = "Encapsulate field: '_balance' (and use property)",
                    apply = true,
                }),
                CancellationToken.None);

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Message)));
            string updated = await File.ReadAllTextAsync(filePath);
            Assert.Contains("public int Balance", updated);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FormatDocument_SingleFile_CheckAndApply_AndOrganizeUsings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-fmt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "Messy.cs");
        try
        {
            string messy = "using System.Text;\nusing System;\nusing System;\nnamespace Demo;\npublic class Messy{\npublic int Add(int a,int b){return a+b;}\n}\n";
            await File.WriteAllTextAsync(filePath, messy);

            FormatDocumentCommand cmd = new();

            // Check-only dry-run
            CommandExecutionResult dryRun = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    organize_usings = true,
                    apply = false,
                }),
                CancellationToken.None);

            Assert.True(dryRun.Ok, string.Join("; ", dryRun.Errors.Select(e => e.Message)));
            JsonElement dryJson = ToJson(dryRun.Data!);
            Assert.True(dryJson.GetProperty("changed").GetBoolean());
            Assert.False(dryJson.GetProperty("wrote_file").GetBoolean());
            Assert.Equal(messy, await File.ReadAllTextAsync(filePath));

            // Apply
            CommandExecutionResult applied = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    organize_usings = true,
                    apply = true,
                }),
                CancellationToken.None);

            Assert.True(applied.Ok, string.Join("; ", applied.Errors.Select(e => e.Message)));
            string formatted = await File.ReadAllTextAsync(filePath);
            Assert.StartsWith("using System;", formatted);
            Assert.Contains("using System.Text;", formatted);
            Assert.Equal(1, formatted.Split("using System;").Length - 1); // deduplicated
            Assert.Contains("public int Add(int a, int b)", formatted);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FormatDocument_MemberSpan_LeavesOtherMembersUntouched()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-fmt-span-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "Scoped.cs");
        try
        {
            await File.WriteAllTextAsync(
                filePath,
                "namespace Demo;\n\npublic class Scoped\n{\n    public int Untouched(int x){return x+1;}\n    public int Target(int a,int b){return a+b;}\n}\n");

            FormatDocumentCommand cmd = new();
            CommandExecutionResult result = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    member_name = "Target",
                    apply = true,
                }),
                CancellationToken.None);

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Message)));
            string updated = await File.ReadAllTextAsync(filePath);
            Assert.Contains("public int Untouched(int x){return x+1;}", updated);
            Assert.Contains("public int Target(int a, int b)", updated);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FormatDocument_CreateFileAndAddMember_OptInFormatWorks()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-fmt-optin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "Sample.cs");
        try
        {
            CreateFileCommand create = new();
            CommandExecutionResult created = await create.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    content = "namespace Demo;public class Sample{public int A(){return 1;}}",
                    format = true,
                    apply = true,
                }),
                CancellationToken.None);
            Assert.True(created.Ok, string.Join("; ", created.Errors.Select(e => e.Message)));
            string afterCreate = await File.ReadAllTextAsync(filePath);
            Assert.Contains("public class Sample", afterCreate);
            Assert.Contains("return 1;", afterCreate);

            AddMemberCommand add = new();
            CommandExecutionResult added = await add.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    type_name = "Sample",
                    member_declaration = "public int B(int x,int y){return x+y;}",
                    format = true,
                    apply = true,
                }),
                CancellationToken.None);
            Assert.True(added.Ok, string.Join("; ", added.Errors.Select(e => e.Message)));
            string afterAdd = await File.ReadAllTextAsync(filePath);
            Assert.Contains("public int B(int x, int y)", afterAdd);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EditTransaction_AbortOnNewErrors_RefusesBrokenEditAndAllowsValidEdit()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-tx-abort-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string filePath = Path.Combine(tempDir, "Worker.cs");
        try
        {
            string original = "namespace Demo;\n\npublic sealed class Worker\n{\n    public int Run() => 42;\n}\n";
            await File.WriteAllTextAsync(filePath, original);

            EditTransactionCommand cmd = new();

            // 1. Broken edit with abort_on_new_errors=true must fail and leave disk untouched.
            CommandExecutionResult broken = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    abort_on_new_errors = true,
                    apply = true,
                    operations = new object[]
                    {
                        new { kind = "replace_text", old_text = "=> 42;", new_text = "=> UnknownIdentifier;" },
                    },
                }),
                CancellationToken.None);

            Assert.False(broken.Ok);
            Assert.Contains(broken.Errors, e => string.Equals(e.Code, "error_regression", StringComparison.Ordinal));
            JsonElement brokenJson = ToJson(broken.Data!);
            Assert.True(brokenJson.GetProperty("aborted_due_to_new_errors").GetBoolean());
            Assert.False(brokenJson.GetProperty("wrote_files").GetBoolean());
            Assert.Equal(original, await File.ReadAllTextAsync(filePath));

            // 2. Valid edit with abort_on_new_errors=true commits cleanly.
            CommandExecutionResult valid = await cmd.ExecuteAsync(
                ToJson(new
                {
                    file_path = filePath,
                    abort_on_new_errors = true,
                    apply = true,
                    operations = new object[]
                    {
                        new { kind = "replace_text", old_text = "=> 42;", new_text = "=> 99;" },
                    },
                }),
                CancellationToken.None);

            Assert.True(valid.Ok, string.Join("; ", valid.Errors.Select(e => e.Message)));
            JsonElement validJson = ToJson(valid.Data!);
            Assert.False(validJson.GetProperty("aborted_due_to_new_errors").GetBoolean());
            Assert.True(validJson.GetProperty("wrote_files").GetBoolean());
            Assert.Contains("=> 99;", await File.ReadAllTextAsync(filePath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ImpactSlice_SolutionFastPath_FindsReferencesCallersAndImplementations()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-impact-fast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string csprojPath = Path.Combine(tempDir, "Demo.csproj");
        string filePath = Path.Combine(tempDir, "Service.cs");
        try
        {
            await File.WriteAllTextAsync(
                csprojPath,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                filePath,
                """
                namespace Demo;

                public interface IRunner
                {
                    int Execute(int x);
                }

                public sealed class RunnerImpl : IRunner
                {
                    public int Execute(int x) => Helper(x);
                    private int Helper(int v) => v + 1;
                }

                public sealed class Caller
                {
                    public int Run(IRunner r) => r.Execute(5);
                }
                """);

            ImpactSliceCommand cmd = new();
            CommandExecutionResult result = await cmd.ExecuteAsync(
                ToJson(new
                {
                    symbol = "Demo.RunnerImpl.Execute",
                    workspace_path = csprojPath,
                    require_workspace = true,
                    brief = true,
                }),
                CancellationToken.None);

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Message)));
            JsonElement json = ToJson(result.Data!);
            JsonElement counts = json.GetProperty("impact_counts");
            Assert.True(counts.GetProperty("callers").GetInt32() >= 1, $"Expected interface caller detected. Full payload: {json.GetRawText()}");
            Assert.True(counts.GetProperty("callees").GetInt32() >= 1, $"Expected callee Helper detected. Full payload: {json.GetRawText()}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
