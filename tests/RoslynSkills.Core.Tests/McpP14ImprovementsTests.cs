using System.Text.Json;
using Microsoft.CodeAnalysis;
using RoslynSkills.Contracts;
using RoslynSkills.Core.Commands;

namespace RoslynSkills.Core.Tests;

public sealed class McpP14ImprovementsTests
{
    [Fact]
    public async Task EditTransaction_CreateFile_CreatesNewFileWithSolutionDiagnosticsAndRefusesOverwriteUnlessRequested()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-p14-create-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string csprojPath = Path.Combine(tempDir, "Sample.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            string existingFile = Path.Combine(tempDir, "Existing.cs");
            await File.WriteAllTextAsync(existingFile, """
                namespace Sample;

                public static class Helper
                {
                    public static int Add(int a, int b) => a + b;
                }
                """);

            string newFilePath = Path.Combine(tempDir, "Sub", "Consumer.cs");
            EditTransactionCommand command = new();

            // 1. Create valid new file referencing Helper in one transaction + verify abort_on_new_errors passes.
            using JsonDocument createInput = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                workspace_path = csprojPath,
                apply = true,
                abort_on_new_errors = true,
                include_diagnostics = true,
                operations = new object[]
                {
                    new
                    {
                        kind = "create_file",
                        file_path = newFilePath,
                        content = """
                            namespace Sample;

                            public sealed class Consumer
                            {
                                public int Run() => Helper.Add(1, 2);
                            }
                            """,
                    },
                },
            }));

            CommandExecutionResult createResult = await command.ExecuteAsync(createInput.RootElement, CancellationToken.None);
            Assert.True(createResult.Ok, string.Join("; ", createResult.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.True(File.Exists(newFilePath));
            using JsonDocument createData = JsonDocument.Parse(JsonSerializer.Serialize(createResult.Data));
            Assert.Equal(1, createData.RootElement.GetProperty("wrote_file_count").GetInt32());
            Assert.Equal(0, createData.RootElement.GetProperty("diagnostics_after_edit").GetProperty("errors").GetInt32());

            // 2. Calling create_file again without overwrite=true must fail cleanly with file_already_exists.
            CommandExecutionResult duplicateResult = await command.ExecuteAsync(createInput.RootElement, CancellationToken.None);
            Assert.False(duplicateResult.Ok);
            Assert.Contains(duplicateResult.Errors, e => e.Code == "file_already_exists");

            // 3. Creating a broken file with abort_on_new_errors=true must abort and leave disk untouched.
            string brokenFilePath = Path.Combine(tempDir, "Sub", "Broken.cs");
            using JsonDocument brokenInput = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                workspace_path = csprojPath,
                apply = true,
                abort_on_new_errors = true,
                include_diagnostics = true,
                operations = new object[]
                {
                    new
                    {
                        kind = "create_file",
                        file_path = brokenFilePath,
                        content = """
                            namespace Sample;

                            public sealed class Broken
                            {
                                public int Run() => Helper.DoesNotExist(1);
                            }
                            """,
                    },
                },
            }));

            CommandExecutionResult brokenResult = await command.ExecuteAsync(brokenInput.RootElement, CancellationToken.None);
            Assert.False(brokenResult.Ok);
            Assert.Contains(brokenResult.Errors, e => e.Code == "error_regression");
            Assert.False(File.Exists(brokenFilePath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EditTransaction_CreateFileFollowedByAddMember_WorksInSingleTransaction()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-p14-chain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "Widget.cs");
            EditTransactionCommand command = new();
            using JsonDocument input = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                file_path = filePath,
                apply = true,
                include_diagnostics = false,
                operations = new object[]
                {
                    new
                    {
                        kind = "create_file",
                        content = "namespace Demo;\n\npublic sealed class Widget\n{\n}\n",
                    },
                    new
                    {
                        kind = "add_member",
                        type_name = "Widget",
                        code = "public int Value => 42;",
                    },
                },
            }));

            CommandExecutionResult result = await command.ExecuteAsync(input.RootElement, CancellationToken.None);
            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}")));
            string written = await File.ReadAllTextAsync(filePath);
            Assert.Contains("public int Value => 42;", written, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WorkspaceSnapshot_ScopedSubfolderFastPath_MatchesWholeProjectDiagnosticsForScopedFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"roslynskills-p14-scoped-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "AreaA"));
        Directory.CreateDirectory(Path.Combine(tempDir, "AreaB"));
        try
        {
            string csprojPath = Path.Combine(tempDir, "ScopedProj.csproj");
            await File.WriteAllTextAsync(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);

            // Create 5 files in AreaB (some with errors) and 1 file in AreaA (with missing interface member + type error)
            // so AreaA is < 60% of the project and takes the scoped per-tree fast path.
            await File.WriteAllTextAsync(Path.Combine(tempDir, "AreaB", "IContract.cs"), """
                namespace ScopedProj;
                public interface IContract { int Compute(); }
                """);
            for (int i = 1; i <= 4; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(tempDir, "AreaB", $"Other{i}.cs"), $$"""
                    namespace ScopedProj;
                    public sealed class Other{{i}}
                    {
                        public int Bad() => UnknownSymbol{{i}};
                    }
                    """);
            }

            string areaAFile = Path.Combine(tempDir, "AreaA", "Impl.cs");
            await File.WriteAllTextAsync(areaAFile, """
                namespace ScopedProj;
                public sealed class Impl : IContract
                {
                    public int Broken() => MissingHelper();
                }
                """);

            GetWorkspaceSnapshotCommand cmd = new();
            using JsonDocument scopedInput = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                workspace_path = csprojPath,
                directory_path = Path.Combine(tempDir, "AreaA"),
                mode = "raw",
                include_diagnostics = true,
                severity_filter = new[] { "Error" },
            }));

            CommandExecutionResult result = await cmd.ExecuteAsync(scopedInput.RootElement, CancellationToken.None);
            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}")));

            using JsonDocument data = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
            JsonElement diags = data.RootElement.GetProperty("diagnostics");
            string[] ids = diags.EnumerateArray().Select(d => d.GetProperty("id").GetString() ?? string.Empty).ToArray();
            // Must catch BOTH CS0535 (unimplemented interface member) AND CS0103 (missing symbol) in AreaA,
            // and must NOT leak any AreaB errors.
            Assert.Contains("CS0535", ids);
            Assert.Contains("CS0103", ids);
            Assert.All(diags.EnumerateArray(), d =>
                Assert.Equal(Path.GetFullPath(areaAFile), Path.GetFullPath(d.GetProperty("file_path").GetString()!), ignoreCase: true));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HotWorkspaceWarmup_ForegroundGuard_PausesAndResumesCleanly()
    {
        // When no foreground request is active, WaitIfForegroundBusyAsync completes synchronously.
        Assert.True(HotWorkspaceWarmup.WaitIfForegroundBusyAsync(CancellationToken.None).IsCompletedSuccessfully);

        Task waitTask;
        using (HotWorkspaceWarmup.EnterForegroundWork())
        {
            waitTask = HotWorkspaceWarmup.WaitIfForegroundBusyAsync(CancellationToken.None);
            Assert.False(waitTask.IsCompleted);
        }

        await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(waitTask.IsCompletedSuccessfully);
    }
}
