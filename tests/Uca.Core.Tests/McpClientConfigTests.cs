using System.Text.Json.Nodes;
using Uca.Core;

namespace Uca.Core.Tests;

public class McpClientConfigTests
{
    const string Exe = @"C:\Users\x\AppData\Local\UCA\bin\uca.exe";

    static JsonNode Node(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void ANewFileGetsTheServer()
    {
        var j = Node(McpClientConfig.WithServer(null, "uca", Exe, ["mcp"]));
        Assert.Equal(Exe, (string?)j["mcpServers"]!["uca"]!["command"]);
        Assert.Equal("mcp", (string?)j["mcpServers"]!["uca"]!["args"]![0]);
    }

    [Fact]
    public void EverythingElseInTheUsersFileIsKept()
    {
        const string user = """
            {
              // the user's own servers and settings
              "globalShortcut": "Ctrl+Space",
              "mcpServers": {
                "files": { "command": "npx", "args": ["-y", "server-filesystem", "C:\\docs"], "env": { "A": "1" } },
                "uca": { "command": "old.exe", "args": [] },
              }
            }
            """;
        var j = Node(McpClientConfig.WithServer(user, "uca", Exe, ["mcp"]));
        Assert.Equal("Ctrl+Space", (string?)j["globalShortcut"]);
        Assert.Equal("npx", (string?)j["mcpServers"]!["files"]!["command"]);
        Assert.Equal("1", (string?)j["mcpServers"]!["files"]!["env"]!["A"]);
        Assert.Equal(Exe, (string?)j["mcpServers"]!["uca"]!["command"]); // an older entry is replaced, not duplicated
    }

    [Theory]
    [InlineData("not json {")]
    [InlineData("[1, 2]")]
    [InlineData("""{ "mcpServers": [] }""")]
    public void AFileItCannotReadIsLeftAlone(string json) =>
        Assert.Throws<FormatException>(() => McpClientConfig.WithServer(json, "uca", Exe, ["mcp"]));

    [Fact]
    public void RemovalTakesOnlyItsOwnEntry()
    {
        var json = McpClientConfig.WithServer("""{ "mcpServers": { "files": { "command": "npx" } } }""", "uca", Exe, ["mcp"]);
        var j = Node(McpClientConfig.WithoutServer(json, "uca")!);
        Assert.Null(j["mcpServers"]!["uca"]);
        Assert.Equal("npx", (string?)j["mcpServers"]!["files"]!["command"]);
        Assert.Null(McpClientConfig.WithoutServer("""{ "mcpServers": {} }""", "uca")); // nothing to remove: nothing to write
        Assert.Null(McpClientConfig.WithoutServer(null, "uca"));
    }
}
