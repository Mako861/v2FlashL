using ServiceLib.V2FlashL;

namespace ServiceLib.Tests.Handler;

[NotInParallel]
public class SubscriptionDuplicateTests
{
    [Test]
    public async Task DuplicateUrlDoesNotChangeSubscriptionOrProfiles()
    {
        TestDatabase.Initialize();
        var db = SQLiteHelper.Instance;
        var url = $"https://example.test/{Guid.NewGuid():N}";
        var item = new SubItem { Id = Guid.NewGuid().ToString("N"), Url = url, Remarks = "original", SubItemType = ESubItemType.Subscription, UserAgent = V2FlashLConstants.UserAgentV2RayN, PreSocksPort = 1234 };
        var profile = new ProfileItem { IndexId = Guid.NewGuid().ToString("N"), Subid = item.Id, IsSub = true };
        try
        {
            await db.InsertAsync(item);
            await db.InsertAsync(profile);
            await (await ConfigDbHandler.AddSubItem(url, SubscriptionMode.V2FlashL)).Should().BeEqualTo(ConfigDbHandler.DuplicateSubscriptionUrl);
            await (await ConfigDbHandler.AddSubItem(url, SubscriptionMode.V2RayN)).Should().BeEqualTo(ConfigDbHandler.DuplicateSubscriptionUrl);
            await (await ConfigDbHandler.AddSubItem(new SubItem { Url = url, SubItemType = ESubItemType.Subscription })).Should().BeEqualTo(ConfigDbHandler.DuplicateSubscriptionUrl);
            var saved = await ConfigDbQuery.GetSubItem(item.Id);
            await saved!.Remarks.Should().BeEqualTo(item.Remarks);
            await saved.UserAgent.Should().BeEqualTo(item.UserAgent);
            await saved.PreSocksPort.Should().BeEqualTo(item.PreSocksPort);
            await (await db.TableAsync<SubItem>().CountAsync(x => x.Url == url)).Should().BeEqualTo(1);
            await (await ConfigDbQuery.GetProfileItem(profile.IndexId))!.Subid.Should().BeEqualTo(item.Id);
        }
        finally
        {
            await db.DeleteAsync(profile);
            await db.DeleteAsync(item);
        }
    }

    [Test]
    public async Task NewUrlIsAdded()
    {
        TestDatabase.Initialize();
        var db = SQLiteHelper.Instance;
        var url = $"https://example.test/{Guid.NewGuid():N}";
        try
        {
            await (await ConfigDbHandler.AddSubItem(url, SubscriptionMode.V2FlashL)).Should().BeEqualTo(0);
            await (await db.TableAsync<SubItem>().CountAsync(x => x.Url == url)).Should().BeEqualTo(1);
        }
        finally
        {
            var items = await db.TableAsync<SubItem>().Where(x => x.Url == url).ToListAsync();
            foreach (var item in items) await db.DeleteAsync(item);
        }
    }
}
