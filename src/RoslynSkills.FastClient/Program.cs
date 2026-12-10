using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RoslynSkills.Core.Commands;

namespace RoslynSkills.FastClient;

/// <summary>
/// <c>roscli</c>: thin native front door that forwards hot-workspace invocations to the warm daemon of the current
/// repository and prints exactly what the managed CLI engine would. Anything it cannot serve falls back transparently
/// to the internal managed engine (<c>../engine/RoslynSkills.Cli.dll</c>, <c>ROSCLI_FULL_PATH</c>, or PATH).
/// </summary>
internal static class Program
{
    private const int ConnectTimeoutMs = 250;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static int Main(string[] args)
    {
        if (args.Length > 0 && !IsDisabled() && !NeedsFullCli(args))
        {
            try
            {
                int? exitCode = TryRunOnDaemon(args);
                if (exitCode.HasValue)
                {
                    return exitCode.Value;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or JsonException or TimeoutException or InvalidOperationException or OperationCanceledException)
            {
                // Fall through to the full CLI; a thin client never fails a call the full CLI could serve.
            }
        }

        return RunFullCli(args);
    }

    private static bool IsDisabled()
    {
        string? mode = Environment.GetEnvironmentVariable("ROSCLI_FAST");
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? daemon = Environment.GetEnvironmentVariable("ROSCLI_DAEMON");
        return string.Equals(daemon, "off", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(daemon, "0", StringComparison.Ordinal) ||
               string.Equals(daemon, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool NeedsFullCli(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "version", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string arg in args)
        {
            if (arg is "--no-daemon" or "--input-stdin" or "--help" or "-h" or "--version" or "-v")
            {
                return true;
            }
        }

        return false;
    }

    private static int? TryRunOnDaemon(string[] args)
    {
        string workingDirectory = Directory.GetCurrentDirectory();
        string repoRoot = RepositoryRootDiscovery.ResolveWorkspaceDaemonRoot(explicitRepoRoot: null);
        string manifestPath = RepositoryRootDiscovery.GetWorkspaceDaemonManifestPath(repoRoot);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        string? transport;
        string? pipeName;
        string? socketPath;
        string? authToken;
        using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath)))
        {
            JsonElement root = manifest.RootElement;
            transport = root.TryGetProperty("Transport", out JsonElement transportElement) && transportElement.ValueKind == JsonValueKind.String
                ? transportElement.GetString()
                : null;
            pipeName = root.TryGetProperty("PipeName", out JsonElement pipeElement) && pipeElement.ValueKind == JsonValueKind.String
                ? pipeElement.GetString()
                : null;
            socketPath = root.TryGetProperty("SocketPath", out JsonElement socketElement) && socketElement.ValueKind == JsonValueKind.String
                ? socketElement.GetString()
                : null;
            authToken = root.TryGetProperty("AuthToken", out JsonElement tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                ? tokenElement.GetString()
                : null;
        }

        using Stream? stream = OpenDaemonStream(transport, pipeName, socketPath);
        if (stream is null)
        {
            return null;
        }

        using (StreamWriter writer = new(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true })
        {
            writer.WriteLine(BuildRequest(args, workingDirectory, authToken));
        }

        using StreamReader reader = new(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
        string? responseLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(responseLine))
        {
            return null;
        }

        using JsonDocument response = JsonDocument.Parse(responseLine);
        JsonElement responseRoot = response.RootElement;
        if (!responseRoot.TryGetProperty("ok", out JsonElement ok) ||
            ok.ValueKind != JsonValueKind.True ||
            !responseRoot.TryGetProperty("data", out JsonElement data) ||
            !data.TryGetProperty("exit_code", out JsonElement exitCodeElement) ||
            !data.TryGetProperty("stdout", out JsonElement stdoutElement))
        {
            return null;
        }

        string stdout = stdoutElement.GetString() ?? string.Empty;
        using Stream output = Console.OpenStandardOutput();
        byte[] bytes = Utf8NoBom.GetBytes(stdout);
        output.Write(bytes, 0, bytes.Length);
        output.Flush();
        return exitCodeElement.GetInt32();
    }

    private static Stream? OpenDaemonStream(string? transport, string? pipeName, string? socketPath)
    {
        bool preferUnixSocket = string.Equals(transport, "unix-socket", StringComparison.OrdinalIgnoreCase) ||
                                (string.IsNullOrWhiteSpace(pipeName) && !string.IsNullOrWhiteSpace(socketPath));
        if (preferUnixSocket)
        {
            if (string.IsNullOrWhiteSpace(socketPath) || !Path.Exists(socketPath))
            {
                return null;
            }

            Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                using CancellationTokenSource connectCts = new(ConnectTimeoutMs);
                socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), connectCts.Token).AsTask().GetAwaiter().GetResult();
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return null;
        }

        if (OperatingSystem.IsWindows() && !File.Exists(@"\\.\pipe\" + pipeName))
        {
            return null;
        }

        NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.None);
        try
        {
            pipe.Connect(ConnectTimeoutMs);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static string BuildRequest(string[] args, string workingDirectory, string? authToken)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter json = new(buffer))
        {
            json.WriteStartObject();
            json.WriteString("id", "fast");
            json.WriteString("method", "cli/run");
            if (!string.IsNullOrWhiteSpace(authToken))
            {
                json.WriteString("auth_token", authToken);
            }

            json.WriteStartObject("input");
            json.WriteStartArray("args");
            foreach (string arg in args)
            {
                json.WriteStringValue(arg);
            }

            json.WriteEndArray();
            json.WriteString("cwd", workingDirectory);
            json.WriteBoolean("stdout_redirected", Console.IsOutputRedirected);
            json.WriteStartObject("env");
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string name &&
                    (name.StartsWith("ROSCLI_", StringComparison.Ordinal) || name.StartsWith("ROSLYNSKILLS_", StringComparison.Ordinal)) &&
                    entry.Value is string value)
                {
                    json.WriteString(name, value);
                }
            }

            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return Utf8NoBom.GetString(buffer.ToArray());
    }

    private static int RunFullCli(string[] args)
    {
        (string FileName, string? PrefixArg)? target = FindFullCli();
        if (target is null)
        {
            Console.Error.WriteLine("roscli: no daemon answered and the managed RoslynSkills CLI engine was not found (checked ../engine/RoslynSkills.Cli.dll and PATH). Set ROSCLI_FULL_PATH to its location.");
            return 127;
        }

        ProcessStartInfo startInfo = new(target.Value.FileName) { UseShellExecute = false };
        if (!string.IsNullOrWhiteSpace(target.Value.PrefixArg))
        {
            startInfo.ArgumentList.Add(target.Value.PrefixArg);
        }

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        string? clientVersion = GetClientInformationalVersion();
        if (!string.IsNullOrWhiteSpace(clientVersion))
        {
            startInfo.Environment["ROSCLI_CLIENT_VERSION"] = clientVersion;
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{target.Value.FileName}'.");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static string? GetClientInformationalVersion()
    {
        Assembly assembly = typeof(Program).Assembly;
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            return info;
        }

        return assembly.GetName().Version?.ToString();
    }

    private static (string FileName, string? PrefixArg)? FindFullCli()
    {
        string? explicitPath = Environment.GetEnvironmentVariable("ROSCLI_FULL_PATH");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath))
            {
                return CreateLaunchTarget(explicitPath);
            }

            // Explicit override pointing to a missing path should not silently fall back elsewhere.
            return null;
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            string? parentDir = Path.GetDirectoryName(baseDir);
            string[] engineDllCandidates = parentDir is not null
                ? new[]
                {
                    Path.Combine(parentDir, "engine", "RoslynSkills.Cli.dll"),
                    Path.Combine(baseDir, "engine", "RoslynSkills.Cli.dll"),
                    Path.Combine(baseDir, "RoslynSkills.Cli.dll"),
                    Path.Combine(parentDir, "cli", "RoslynSkills.Cli.dll"),
                }
                : new[]
                {
                    Path.Combine(baseDir, "engine", "RoslynSkills.Cli.dll"),
                    Path.Combine(baseDir, "RoslynSkills.Cli.dll"),
                };
            foreach (string dllCandidate in engineDllCandidates)
            {
                if (File.Exists(dllCandidate))
                {
                    return CreateLaunchTarget(dllCandidate);
                }
            }
        }

        string? processPath = Environment.ProcessPath;
        string selfFullPath = !string.IsNullOrWhiteSpace(processPath) &&
                              !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(processPath)
            : string.Empty;
        string[] names = OperatingSystem.IsWindows()
            ? new[] { "RoslynSkills.Cli.exe", "roscli.exe", "roscli-full.exe", "roscli-slow.exe" }
            : new[] { "RoslynSkills.Cli", "roscli", "roscli-full", "roscli-slow" };
        IEnumerable<string> directories = (string.IsNullOrWhiteSpace(baseDir) ? Array.Empty<string>() : new[] { baseDir })
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (string directory in directories)
        {
            foreach (string name in names)
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate) &&
                    (string.IsNullOrEmpty(selfFullPath) || !string.Equals(Path.GetFullPath(candidate), selfFullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    return CreateLaunchTarget(candidate);
                }
            }
        }

        return null;
    }

    private static (string FileName, string? PrefixArg) CreateLaunchTarget(string path)
        => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? (ResolveDotnetExecutable(), path)
            : (path, null);

    private static string ResolveDotnetExecutable()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(processPath))
        {
            return processPath;
        }

        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string candidate = Path.Combine(dotnetRoot, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            if (File.Exists(programFiles))
            {
                return programFiles;
            }
        }
        else
        {
            foreach (string unixCandidate in new[] { "/usr/local/share/dotnet/dotnet", "/usr/share/dotnet/dotnet" })
            {
                if (File.Exists(unixCandidate))
                {
                    return unixCandidate;
                }
            }
        }

        return "dotnet";
    }
}
