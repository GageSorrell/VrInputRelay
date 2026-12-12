using VrInputRelay.Core;

namespace VrInputRelay.Tests;

[TestClass]
public sealed class CliLocatorTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "vr-input-relay-locator");
    private static readonly string AppFolder = Path.Combine(Root, "Application", "VrInputRelay.App", "bin");
    private static readonly string NodeFolder = Path.Combine(Root, "node");
    private static readonly string Node = Path.Combine(NodeFolder, "node.exe");

    private static Func<string, string?> Environment(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(value => value.Name, value => value.Value);
        map.TryAdd("PATH", $"C:\\nowhere{Path.PathSeparator}{NodeFolder}");
        return name => map.GetValueOrDefault(name);
    }

    [TestMethod]
    public void TheBuiltCliWinsOverTheSource()
    {
        string built = Path.Combine(Root, "Package", "Distribution", "Main.js");
        string source = Path.Combine(Root, "Package", "Source", "Main.ts");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { built, source, Node };

        var command = CliLocator.Locate(AppFolder, Environment(), files.Contains);

        Assert.AreEqual(Node, command.Executable);
        CollectionAssert.AreEqual(new[] { built, "serve", "--json" }, command.Arguments.ToArray());
        Assert.AreEqual(Path.Combine(Root, "Package"), command.WorkingDirectory);

        files.Remove(built);
        command = CliLocator.Locate(AppFolder, Environment(), files.Contains);
        Assert.AreEqual(source, command.Arguments[0]);
    }

    [TestMethod]
    [DataRow(CliLocator.CliVariable, CliLocator.NodeVariable)]
    [DataRow("QUEST_INPUT_FORWARDER_CLI", "QUEST_INPUT_FORWARDER_NODE")]
    public void TheEnvironmentOverridesTheCliAndNode(string cliVariable, string nodeVariable)
    {
        string cli = Path.Combine(Root, "custom", "Main.js");
        string node = Path.Combine(Root, "other", "node.exe");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cli, node, Node };

        var command = CliLocator.Locate(AppFolder,
            Environment((cliVariable, cli), (nodeVariable, node)), files.Contains);

        Assert.AreEqual(node, command.Executable);
        Assert.AreEqual(cli, command.Arguments[0]);
    }

    [TestMethod]
    public void AnExecutableOverrideRunsDirectly()
    {
        string cli = Path.Combine(Root, "vr-input-relay.exe");

        var command = CliLocator.Locate(AppFolder, Environment((CliLocator.CliVariable, cli)), path => path == cli);

        Assert.AreEqual(cli, command.Executable);
        CollectionAssert.AreEqual(new[] { "serve", "--json" }, command.Arguments.ToArray());
    }

    [TestMethod]
    public void MissingPiecesAreExplained()
    {
        string source = Path.Combine(Root, "Package", "Source", "Main.ts");

        var noCli = Assert.ThrowsExactly<CliLaunchException>(() => CliLocator.Locate(AppFolder, Environment(), _ => false));
        Assert.AreEqual("CliNotFound", noCli.Problem.Code);

        var badOverride = Assert.ThrowsExactly<CliLaunchException>(() =>
            CliLocator.Locate(AppFolder, Environment((CliLocator.CliVariable, "missing.js")), _ => false));
        Assert.AreEqual("CliNotFound", badOverride.Problem.Code);
        StringAssert.Contains(badOverride.Problem.Guidance[0], CliLocator.CliVariable);

        var noNode = Assert.ThrowsExactly<CliLaunchException>(() =>
            CliLocator.Locate(AppFolder, Environment(), path => path == source));
        Assert.AreEqual("NodeNotFound", noNode.Problem.Code);
        Assert.IsNotEmpty(noNode.Problem.Guidance);
    }
}
