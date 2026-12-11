using System.Text.Json;
using Studiofed.Web.Controllers;
using Studiofed.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Studiofed.Web.Tests;

public sealed class InstanceControllerTests
{
    [Fact]
    public async Task NodeInfo_ReportsBakedAppVersion()
    {
        var controller = BuildController(new Dictionary<string, string?> { ["APP_VERSION"] = "1.5.0+abc1234" });

        var software = await GetSoftware(controller);

        Assert.Equal("studiofed", software.GetProperty("name").GetString());
        Assert.Equal("1.5.0+abc1234", software.GetProperty("version").GetString());
    }

    [Fact]
    public async Task NodeInfo_FallsBackToDevVersionWhenUnset()
    {
        var controller = BuildController(new Dictionary<string, string?>());

        var software = await GetSoftware(controller);

        Assert.Equal("0.0.0-dev", software.GetProperty("version").GetString());
    }

    private static async Task<JsonElement> GetSoftware(InstanceController controller)
    {
        var result = await controller.NodeInfo(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonSerializer.SerializeToElement(ok.Value).GetProperty("software");
    }

    private static InstanceController BuildController(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new InstanceController(new StubStatsRepository(), configuration, new PublicUrls(Microsoft.Extensions.Options.Options.Create(new Studiofed.Web.Options.FederationOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private sealed class StubStatsRepository : IInstanceStatsRepository
    {
        public Task<(int userCount, int postCount, int localCommentCount)> GetStatsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult((1, 2, 3));
    }
}
