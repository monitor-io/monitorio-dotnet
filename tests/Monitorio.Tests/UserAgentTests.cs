using System.Text.RegularExpressions;
using Xunit;

namespace Monitorio.Tests;

public class UserAgentTests
{
    [Fact]
    public void User_agent_carries_the_package_version()
    {
        Assert.Matches(new Regex(@"^monitorio-dotnet/\d+\.\d+\.\d+$"), MonitorioClient.UserAgent);
    }
}
