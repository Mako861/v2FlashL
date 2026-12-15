using ServiceLib.ViewModels;

namespace ServiceLib.Tests.Handler;

[NotInParallel]
public class DefaultServerSelectionTests
{
    [Test]
    public async Task MissingActiveCustomProfileSelectsFirstAndMarksOnlyItActive()
    {
        TestDatabase.Initialize();
        var db = SQLiteHelper.Instance;
        var previousConfig = ConfigState.Instance.Current;
        var subId = Guid.NewGuid().ToString("N");
        var config = new Config { IndexId = "missing", SubIndexId = subId, GuiItem = new GUIItem() };
        var first = new ProfileItem { IndexId = Guid.NewGuid().ToString("N"), Subid = subId, ConfigType = EConfigType.Custom, Port = 0 };
        var second = new ProfileItem { IndexId = Guid.NewGuid().ToString("N"), Subid = subId, ConfigType = EConfigType.Custom, Port = 0 };
        try
        {
            ConfigState.Instance.SetCurrent(config);
            await db.InsertAsync(first);
            await db.InsertAsync(second);
            await ConfigTextHandler.ResetDefaultServer();
            var models = await ConfigDbQuery.ProfileModels(subId, "");
            var expected = models![0].IndexId;
            var viewModel = new ProfilesViewModel();
            var method = typeof(ProfilesViewModel).GetMethod("GetProfileItemsEx", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var task = (Task<List<ProfileItemModel>?>)method.Invoke(viewModel, [subId, ""])!;
            var displayed = (await task)!;
            await config.IndexId.Should().BeEqualTo(expected);
            await config.PreIndexId.Should().BeEqualTo("missing");
            await (await ConfigTextHandler.GetDefaultServer())!.IndexId.Should().BeEqualTo(expected);
            await displayed.Count(x => x.IsActive).Should().BeEqualTo(1);
            await displayed.Single(x => x.IsActive).IndexId.Should().BeEqualTo(expected);
        }
        finally
        {
            await db.DeleteAsync(first);
            await db.DeleteAsync(second);
            ConfigState.Instance.SetCurrent(previousConfig);
            await ConfigTextHandler.SaveConfig();
        }
    }
}
