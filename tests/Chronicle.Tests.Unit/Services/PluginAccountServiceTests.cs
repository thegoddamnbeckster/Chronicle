using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins.Models;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

/// <summary>A plugin that declares account_settings belongs to one person; one that does not behaves as before.</summary>
public class PluginAccountServiceTests
{
    private const string Account = "chronicle.plugin.account";
    private const string Plain = "chronicle.plugin.plain";

    private static (PluginAccountService Service, ChronicleDbContext Db) Make()
    {
        var db = new ChronicleDbContext(new DbContextOptionsBuilder<ChronicleDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Users.AddRange(new User { Id = 1, Username = "a", IsActive = true }, new User { Id = 2, Username = "b", IsActive = true }, new User { Id = 3, Username = "c", IsActive = false });
        db.SaveChanges();
        var registry = new Mock<IPluginRegistry>();
        registry.Setup(r => r.GetManifest(Account)).Returns(new PluginManifest { PluginId = Account, AccountSettings = ["personal_token"] });
        registry.Setup(r => r.GetManifest(Plain)).Returns(new PluginManifest { PluginId = Plain });
        return (new PluginAccountService(db, registry.Object), db);
    }

    [Fact]
    public async Task APluginWithNoAccountSettings_ImportsForTheRequester_OrTheFirstUser()
    {
        var (service, _) = Make();
        Assert.Equal(2, (await service.ResolveImportUserAsync(Plain, 2)).UserId);
        Assert.Equal(1, (await service.ResolveImportUserAsync(Plain, null)).UserId);
    }

    [Fact]
    public async Task AnAccountPluginNobodyConnected_IsRefused_WithHowToConnect()
    {
        var (service, _) = Make();
        var result = await service.ResolveImportUserAsync(Account, 1);
        Assert.False(result.Allowed);
        Assert.Equal("ACCOUNT_NOT_CONNECTED", result.ErrorCode);
    }

    [Fact]
    public async Task ABoundPlugin_ImportsForItsOwner_AndRefusesEveryoneElse()
    {
        var (service, _) = Make();
        await service.BindAsync(Account, 2);

        Assert.Equal(2, (await service.ResolveImportUserAsync(Account, 2)).UserId);
        Assert.Equal(2, (await service.ResolveImportUserAsync(Account, null)).UserId);   // a scheduled run is the owner's
        var other = await service.ResolveImportUserAsync(Account, 1);
        Assert.Equal("NOT_ACCOUNT_OWNER", other.ErrorCode);
    }

    [Fact]
    public async Task ADeactivatedOwner_IsRefused_AndABoundPlugin_CanBeRebound_OrUnbound()
    {
        var (service, _) = Make();
        await service.BindAsync(Account, 3);
        Assert.Equal("OWNER_DEACTIVATED", (await service.ResolveImportUserAsync(Account, null)).ErrorCode);

        await service.BindAsync(Account, 1);
        Assert.Equal(1, await service.GetOwnerIdAsync(Account));
        await service.UnbindAsync(Account);
        Assert.Null(await service.GetOwnerIdAsync(Account));
        Assert.Equal("ACCOUNT_NOT_CONNECTED", (await service.ResolveImportUserAsync(Account, null)).ErrorCode);
    }
}
