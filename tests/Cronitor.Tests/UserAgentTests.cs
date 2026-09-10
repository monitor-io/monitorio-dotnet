using System.Text.RegularExpressions;
using Xunit;

namespace Cronitor.Tests;

public class UserAgentTests
{
    [Fact]
    public void User_agent_carries_the_package_version()
    {
        Assert.Matches(new Regex(@"^cronitor-dotnet/\d+\.\d+\.\d+$"), CronitorClient.UserAgent);
    }
}
