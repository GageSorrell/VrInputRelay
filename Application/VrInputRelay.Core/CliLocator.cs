namespace VrInputRelay.Core;

/// <summary>
/// Finds the <c>vr-input-relay</c> CLI and the Node.js executable that runs it.
/// </summary>
public static class CliLocator
{
    /// <summary>Overrides the CLI entry point: a <c>.js</c> or <c>.ts</c> file run with Node, or an executable.</summary>
    public const string CliVariable = "VR_INPUT_RELAY_CLI";

    /// <summary>Overrides the Node.js executable.</summary>
    public const string NodeVariable = "VR_INPUT_RELAY_NODE";

    private const string LegacyCliVariable = "QUEST_INPUT_FORWARDER_CLI";
    private const string LegacyNodeVariable = "QUEST_INPUT_FORWARDER_NODE";

    /// <summary>The service-mode arguments placed after the entry point.</summary>
    public static IReadOnlyList<string> ServeArguments { get; } = ["serve", "--json"];

    /// <summary>
    /// Builds the command that runs <c>serve --json</c>. The CLI override wins; otherwise
    /// the nearest <c>Package</c> folder above <paramref name="baseDirectory"/> supplies the
    /// built <c>Distribution/Main.js</c>, or else <c>Source/Main.ts</c>, which Node runs directly.
    /// </summary>
    public static CliCommand Locate(
        string baseDirectory,
        Func<string, string?>? environment = null,
        Func<string, bool>? fileExists = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        string entry = FindEntry(baseDirectory, environment, fileExists);
        bool script = entry.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            || entry.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
            || entry.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
        string workingDirectory = PackageRoot(entry) ?? Path.GetDirectoryName(entry) ?? baseDirectory;
        return script
            ? new CliCommand(FindNode(environment, fileExists), [entry, .. ServeArguments], workingDirectory)
            : new CliCommand(entry, ServeArguments, workingDirectory);
    }

    private static string FindEntry(string baseDirectory, Func<string, string?> environment, Func<string, bool> fileExists)
    {
        string variable = CliVariable;
        string? overridden = environment(variable);
        if (string.IsNullOrWhiteSpace(overridden))
        {
            variable = LegacyCliVariable;
            overridden = environment(variable);
        }

        if (!string.IsNullOrWhiteSpace(overridden))
        {
            string full = Path.GetFullPath(overridden);
            if (fileExists(full))
                return full;
            throw new CliLaunchException(new Problem(
                "CliNotFound",
                $"{variable} names a file that does not exist: {full}",
                [$"Fix or clear the {variable} environment variable."]));
        }

        for (var directory = new DirectoryInfo(baseDirectory); directory is not null; directory = directory.Parent)
        {
            string package = Path.Combine(directory.FullName, "Package");
            foreach (string candidate in new[]
            {
                Path.Combine(package, "Distribution", "Main.js"),
                Path.Combine(package, "Source", "Main.ts")
            })
            {
                if (fileExists(candidate))
                    return candidate;
            }
        }

        throw new CliLaunchException(new Problem(
            "CliNotFound",
            "The vr-input-relay command-line tool was not found.",
            [
                "Run the app from the repository's Application folder so it can find Package.",
                $"Or set {CliVariable} to the CLI's Main.js."
            ]));
    }

    private static string FindNode(Func<string, string?> environment, Func<string, bool> fileExists)
    {
        string? overridden = environment(NodeVariable);
        if (string.IsNullOrWhiteSpace(overridden))
            overridden = environment(LegacyNodeVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            string full = Path.GetFullPath(overridden);
            if (fileExists(full))
                return full;
        }

        foreach (string directory in (environment("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(directory.Trim().Trim('"'), "node.exe");
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (fileExists(candidate))
                return candidate;
        }

        throw new CliLaunchException(new Problem(
            "NodeNotFound",
            "Node.js was not found, so the forwarding service cannot run.",
            [
                "Install Node.js 26 and make sure node is on PATH, then select Retry.",
                $"Or set {NodeVariable} to the full path of node.exe."
            ]));
    }

    /* Source/Main.ts and Distribution/Main.js sit one level below the package root. */
    private static string? PackageRoot(string entry)
    {
        string? folder = Path.GetDirectoryName(entry);
        string? name = folder is null ? null : Path.GetFileName(folder);
        return name is "Source" or "Distribution" ? Path.GetDirectoryName(folder) : null;
    }
}
