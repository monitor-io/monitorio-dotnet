using System.Text.RegularExpressions;
using Xunit;

namespace Monitorio.Tests;

public class UserAgentTests
{
    [Fact]
    public void User_agent_has_the_unified_format()
    {
        Assert.Matches(new Regex(@"^monitorio-dotnet/\d+\.\d+\.\d+ \(dotnet/\d+\.\d+\.\d+; [a-z]+/[a-z0-9_]+\)$"), MonitorioClient.UserAgent);
    }
}
