using DesktopPilot.Core.Acp;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class SpeedStep2AgentTests
{
    [Fact]
    public void CustomAgent_Writes_Strictly_Inside_Isolated_Workspace_And_Updates_AcpArgs()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"dp-agent-ws-{Guid.NewGuid():N}");
        var client = new AcpSessionClient(workspaceDir: tempWs);

        Assert.Equal("acp --process-per-session --include-default-customizations=false", client.BuildAcpArguments());

        client.UseMinimalCustomAgent = true;
        Assert.Equal("acp --process-per-session --include-default-customizations=false --agent desktop-pilot", client.BuildAcpArguments());

        var agentPath = client.EnsureIsolatedCustomAgentFile();
        Assert.StartsWith(tempWs, agentPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(agentPath));

        var content = File.ReadAllText(agentPath);
        Assert.Contains("name: desktop-pilot", content);
        Assert.Contains("tools: []", content);
        Assert.Contains("excludeDefaultComponents: true", content);

        if (Directory.Exists(tempWs)) Directory.Delete(tempWs, true);
    }
}
