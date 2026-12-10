using RoslynSkills.Contracts;
using RoslynSkills.Core;
using System.Text.Json;
using Xunit;

namespace RoslynSkills.Core.Tests;

public sealed class NamedAnchorTransactionTests
{
    [Fact]
    public async Task Transaction_ChainsAddUsing_ReplaceInMember_ReplaceMember_AddMember_RemoveMember_RemoveUsing_Atomically()
    {
        string tempDir = CreateTempDir("chain");
        try
        {
            string filePath = Path.Combine(tempDir, "Worker.cs");
            await File.WriteAllTextAsync(filePath, """
                using System;
                using System.Collections.Generic;
                using System.Linq;

                namespace Demo;

                public static class Worker
                {
                    public static string Run(string input)
                    {
                        var marker = "old";
                        return Format(input, marker);
                    }

                    /// <summary>Formats a value.</summary>
                    private static string Format(string value, string tag)
                    {
                        return $"{tag}:{value}";
                    }

                    private static int UnusedLegacy() => 42;
                }
                """.Replace("\r\n", "\n"));

            CommandExecutionResult result = await RunTransactionAsync(new
            {
                file_path = filePath,
                abort_on_new_errors = true,
                operations = new object[]
                {
                    new { kind = "add_using", @namespace = "System.Text" },
                    new { kind = "remove_using", @namespace = "System.Linq" },
                    new { kind = "replace_in_member", member_name = "Run", old_text = "\"old\"", new_text = "\"v2\"" },
                    new
                    {
                        kind = "replace_member",
                        member_name = "Format",
                        new_text = """
                        private static string Format(string value, string tag)
                        {
                            var sb = new StringBuilder();
                            sb.Append(tag).Append(':').Append(value);
                            return sb.ToString();
                        }
                        """,
                    },
                    new
                    {
                        kind = "add_member",
                        type_name = "Worker",
                        after_member = "Format",
                        member_declaration = "private static string Wrap(string s) => \"[\" + s + \"]\";",
                    },
                    new { kind = "remove_member", member_name = "UnusedLegacy" },
                },
            });

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}")));
            JsonElement data = JsonSerializer.SerializeToElement(result.Data);
            Assert.Equal(6, data.GetProperty("succeeded_operations").GetInt32());
            Assert.Equal(0, data.GetProperty("failed_operations").GetInt32());
            Assert.Equal(0, data.GetProperty("diagnostics_after_edit").GetProperty("errors").GetInt32());

            string updated = await File.ReadAllTextAsync(filePath);
            Assert.Contains("using System.Text;", updated);
            Assert.DoesNotContain("using System.Linq;", updated);
            Assert.Contains("var marker = \"v2\";", updated);
            Assert.Contains("/// <summary>Formats a value.</summary>", updated);
            Assert.Contains("new StringBuilder()", updated);
            Assert.Contains("private static string Wrap(string s)", updated);
            Assert.DoesNotContain("UnusedLegacy", updated);

            // Verify Wrap was placed after Format
            Assert.True(updated.IndexOf("new StringBuilder()", StringComparison.Ordinal) < updated.IndexOf("Wrap(string s)", StringComparison.Ordinal));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task AddUsing_AndRemoveUsing_AreIdempotent_AndRespectHeaderDirectivesAndSortOrder()
    {
        string tempDir = CreateTempDir("usings");
        try
        {
            string fileWithHeader = Path.Combine(tempDir, "NoUsings.cs");
            await File.WriteAllTextAsync(fileWithHeader, """
                #nullable enable
                // Copyright header

                namespace Demo;

                public sealed class Sample { }
                """.Replace("\r\n", "\n"));

            CommandExecutionResult first = await RunTransactionAsync(new
            {
                file_path = fileWithHeader,
                operations = new object[]
                {
                    new { kind = "add_using", @namespace = "System.Text" },
                    new { kind = "add_using", @namespace = "System.IO" },
                    new { kind = "add_using", @namespace = "System.Math", @static = true },
                    new { kind = "add_using", @namespace = "System.Text.StringBuilder", alias = "Sb" },
                    new { kind = "add_using", @namespace = "System.IO" }, // duplicate -> idempotent no-op
                    new { kind = "remove_using", @namespace = "System.NonExistent" }, // absent -> idempotent no-op
                },
            });

            Assert.True(first.Ok, string.Join("; ", first.Errors.Select(e => $"{e.Code}: {e.Message}")));
            JsonElement data = JsonSerializer.SerializeToElement(first.Data);
            JsonElement ops = data.GetProperty("operations");
            Assert.True(ops[0].GetProperty("changed").GetBoolean());
            Assert.True(ops[1].GetProperty("changed").GetBoolean());
            Assert.True(ops[2].GetProperty("changed").GetBoolean());
            Assert.True(ops[3].GetProperty("changed").GetBoolean());
            Assert.False(ops[4].GetProperty("changed").GetBoolean());
            Assert.False(ops[5].GetProperty("changed").GetBoolean());

            string updated = await File.ReadAllTextAsync(fileWithHeader);
            int headerPos = updated.IndexOf("#nullable enable", StringComparison.Ordinal);
            int commentPos = updated.IndexOf("// Copyright header", StringComparison.Ordinal);
            int ioPos = updated.IndexOf("using System.IO;", StringComparison.Ordinal);
            int textPos = updated.IndexOf("using System.Text;", StringComparison.Ordinal);
            int nsPos = updated.IndexOf("namespace Demo;", StringComparison.Ordinal);

            Assert.True(headerPos < commentPos);
            Assert.True(commentPos < ioPos);
            Assert.True(ioPos < textPos); // sorted alphabetically
            Assert.True(textPos < nsPos);
            Assert.Contains("using static System.Math;", updated);
            Assert.Contains("using Sb = System.Text.StringBuilder;", updated);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task ReplaceMember_SupportsBodyMode_AndExpressionToBlockConversion()
    {
        string tempDir = CreateTempDir("body");
        try
        {
            string filePath = Path.Combine(tempDir, "Calc.cs");
            await File.WriteAllTextAsync(filePath, """
                namespace Demo;

                public sealed class Calc
                {
                    public int Double(int x) => x * 2;

                    public int Add(int a, int b)
                    {
                        return a + b;
                    }

                    public int Factor => 10;
                }
                """.Replace("\r\n", "\n"));

            CommandExecutionResult result = await RunTransactionAsync(new
            {
                file_path = filePath,
                operations = new object[]
                {
                    new
                    {
                        kind = "replace_member",
                        member_name = "Double",
                        mode = "body",
                        new_text = "var doubled = x + x;\nreturn doubled;",
                    },
                    new
                    {
                        kind = "replace_member",
                        member_name = "Add",
                        mode = "body",
                        new_text = "=> checked(a + b);",
                    },
                    new
                    {
                        kind = "replace_member",
                        member_name = "Factor",
                        mode = "body",
                        new_text = "=> 42;",
                    },
                },
            });

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}")));
            JsonElement data = JsonSerializer.SerializeToElement(result.Data);
            Assert.Equal(0, data.GetProperty("diagnostics_after_edit").GetProperty("errors").GetInt32());

            string updated = await File.ReadAllTextAsync(filePath);
            Assert.Contains("var doubled = x + x;", updated);
            Assert.Contains("public int Add(int a, int b) => checked(a + b);", updated);
            Assert.Contains("public int Factor => 42;", updated);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task OverloadAndNestedType_Disambiguation_AndAmbiguousAtomicRollback()
    {
        string tempDir = CreateTempDir("overloads");
        try
        {
            string filePath = Path.Combine(tempDir, "Overloads.cs");
            string initial = """
                namespace Demo;

                public sealed class Outer
                {
                    public int Compute(int x) => x + 1;
                    public int Compute(string s) => s.Length;

                    public sealed class Inner
                    {
                        public int Compute(int x) => x * 2;
                    }
                }
                """.Replace("\r\n", "\n");
            await File.WriteAllTextAsync(filePath, initial);

            // Ambiguous call fails atomically and leaves file unchanged.
            CommandExecutionResult ambiguous = await RunTransactionAsync(new
            {
                file_path = filePath,
                operations = new object[]
                {
                    new { kind = "add_using", @namespace = "System" },
                    new { kind = "replace_member", member_name = "Compute", mode = "body", new_text = "=> 0;" },
                },
            });

            Assert.False(ambiguous.Ok);
            Assert.Contains(ambiguous.Errors, e => e.Code == "member_name_ambiguous");
            Assert.Equal(initial, await File.ReadAllTextAsync(filePath));

            // Disambiguate by type_name + parameter_types and qualified Nested.Member.
            CommandExecutionResult disambiguated = await RunTransactionAsync(new
            {
                file_path = filePath,
                operations = new object[]
                {
                    new
                    {
                        kind = "replace_member",
                        type_name = "Outer",
                        member_name = "Compute",
                        parameter_types = new[] { "string" },
                        mode = "body",
                        new_text = "=> s.Trim().Length;",
                    },
                    new
                    {
                        kind = "replace_member",
                        member_name = "Outer.Inner.Compute",
                        mode = "body",
                        new_text = "=> x * 3;",
                    },
                    new
                    {
                        kind = "add_member",
                        type_name = "Outer.Inner",
                        position = "start",
                        member_declaration = "public int Offset => 1;",
                    },
                },
            });

            Assert.True(disambiguated.Ok, string.Join("; ", disambiguated.Errors.Select(e => $"{e.Code}: {e.Message}")));
            string updated = await File.ReadAllTextAsync(filePath);
            Assert.Contains("public int Compute(int x) => x + 1;", updated);
            Assert.Contains("public int Compute(string s) => s.Trim().Length;", updated);
            Assert.Contains("public int Offset => 1;", updated);
            Assert.Contains("public int Compute(int x) => x * 3;", updated);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task AddMember_ExpandsBodylessRecord_AndSupportsBeforeMember()
    {
        string tempDir = CreateTempDir("record");
        try
        {
            string filePath = Path.Combine(tempDir, "Point.cs");
            await File.WriteAllTextAsync(filePath, """
                namespace Demo;

                public sealed record Point(int X, int Y);
                """.Replace("\r\n", "\n"));

            CommandExecutionResult result = await RunTransactionAsync(new
            {
                file_path = filePath,
                operations = new object[]
                {
                    new
                    {
                        kind = "add_member",
                        type_name = "Point",
                        member_declaration = "public int Sum() => X + Y;",
                    },
                    new
                    {
                        kind = "add_member",
                        before_member = "Sum",
                        member_declaration = "public bool IsOrigin => X == 0 && Y == 0;",
                    },
                },
            });

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}")));
            JsonElement data = JsonSerializer.SerializeToElement(result.Data);
            Assert.Equal(0, data.GetProperty("diagnostics_after_edit").GetProperty("errors").GetInt32());

            string updated = await File.ReadAllTextAsync(filePath);
            int originIdx = updated.IndexOf("IsOrigin", StringComparison.Ordinal);
            int sumIdx = updated.IndexOf("Sum()", StringComparison.Ordinal);
            Assert.True(originIdx > 0 && sumIdx > originIdx);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task ReplaceInMember_ScopesStrictlyToMember_AndFormatOptionFormatsChangedSpans()
    {
        string tempDir = CreateTempDir("scoped-format");
        try
        {
            string filePath = Path.Combine(tempDir, "Scoped.cs");
            await File.WriteAllTextAsync(filePath, """
                namespace Demo;

                public sealed class Scoped
                {
                    public int First()
                    {
                        return 1;
                    }

                    public int Second()
                    {
                        return 1;
                    }
                }
                """.Replace("\r\n", "\n"));

            CommandExecutionResult result = await RunTransactionAsync(new
            {
                file_path = filePath,
                format = true,
                operations = new object[]
                {
                    new
                    {
                        kind = "replace_in_member",
                        member_name = "Second",
                        old_text = "return 1;",
                        new_text = "return   1+2;",
                    },
                },
            });

            Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Message}")));
            string updated = await File.ReadAllTextAsync(filePath);
            // First() still has return 1; Second() was updated and formatted cleanly.
            Assert.Contains("public int First()\n    {\n        return 1;\n    }", updated);
            Assert.Contains("return 1 + 2;", updated);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact]
    public async Task MultiFileNamedAnchorTransaction_AbortsOnNewErrorsWithoutWritingAnyFile()
    {
        string tempDir = CreateTempDir("abort-multi");
        try
        {
            string fileA = Path.Combine(tempDir, "A.cs");
            string fileB = Path.Combine(tempDir, "B.cs");
            string originalA = "namespace Demo;\npublic static class A { public static int Value() => 1; }\n";
            string originalB = "namespace Demo;\npublic static class B { public static int Use() => A.Value(); }\n";
            await File.WriteAllTextAsync(fileA, originalA);
            await File.WriteAllTextAsync(fileB, originalB);

            CommandExecutionResult result = await RunTransactionAsync(new
            {
                abort_on_new_errors = true,
                operations = new object[]
                {
                    new
                    {
                        kind = "add_member",
                        file_path = fileA,
                        type_name = "A",
                        member_declaration = "public static int Extra() => 2;",
                    },
                    new
                    {
                        kind = "replace_member",
                        file_path = fileB,
                        member_name = "Use",
                        mode = "body",
                        new_text = "=> A.DoesNotExist();",
                    },
                },
            });

            Assert.False(result.Ok);
            Assert.Contains(result.Errors, e => e.Code == "error_regression");
            Assert.Equal(originalA, await File.ReadAllTextAsync(fileA));
            Assert.Equal(originalB, await File.ReadAllTextAsync(fileB));
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    private static async Task<CommandExecutionResult> RunTransactionAsync(object payload)
    {
        ICommandRegistry registry = DefaultRegistryFactory.Create();
        Assert.True(registry.TryGet("edit.transaction", out IAgentCommand? command));
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        return await command!.ExecuteAsync(doc.RootElement, CancellationToken.None);
    }

    private static string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"roslynskills-named-tx-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
