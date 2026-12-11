using Refund.Jobs.Fs.Warp;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Utils;

namespace Refund.Tests.Warp;

/// <summary>The changes bar Setup shows for a draft: its lines, what applying does, and the Apply button.</summary>
public sealed class WarpSetupModelTests
{
    [Fact]
    public void ADraftThatRedoesResultsSaysHowManyAndAsksFirst()
    {
        using var f=new WarpSessionFixture();f.AddMovie();f.AddMovie();
        f.Session.EditDraft([new DraftPatch(nameof(WarpSettings.TotalDose),f.Session.Settings.TotalDose+10)]);
        var bar=WarpSetupModel.Bar(f.Session.Setup,1,true,null);
        Assert.True(bar.Drafted);
        var item=Assert.Single(bar.Items);Assert.Equal("Microscope & camera · Total dose",item.Path);Assert.Equal(1,bar.ChangeCount);
        Assert.Equal("Apply and redo 2 movies",bar.Primary.Label);Assert.Null(bar.Primary.Blocked);Assert.True(bar.Confirm);
        Assert.StartsWith("Redoes 2 movies from ",bar.Impact.Consequences[0]);
        Assert.Equal(["Redoes","Movies"],Assert.Single(bar.Impact.Tables.Where(t=>t.Heads[0]=="Redoes")).Heads);
    }
    [Fact]
    public void ADraftThatRedoesNothingAppliesWithoutAsking()
    {
        using var f=new WarpSessionFixture();f.AddMovie();
        f.Session.EditDraft([new DraftPatch(nameof(WarpSettings.EpuOpticsGroups),!f.Session.Settings.EpuOpticsGroups)]);
        var bar=WarpSetupModel.Bar(f.Session.Setup,1,true,null);
        Assert.Equal("Apply",bar.Primary.Label);Assert.False(bar.Confirm);Assert.Equal(["Redoes nothing"],bar.Impact.Consequences);
    }
    [Fact]
    public void AnAddedFolderIsListedByItselfAndLookedInAnew()
    {
        using var f=new WarpSessionFixture();f.AddMovie();
        var folders=f.Session.Settings.Folders;
        f.Session.EditDraft([new DraftPatch(nameof(WarpSettings.Folders),new ValueList<WarpInputFolder>([..folders,new(){Number=2,Path=Path.Combine(f.Root,"grid2"),Pattern="*.tiff"}]))]);
        var bar=WarpSetupModel.Bar(f.Session.Setup,2,true,null);
        Assert.Equal("folder 2 added (.../grid2 · *.tiff)",Assert.Single(bar.Items).After);
        Assert.Contains("Looks for movies in folder 2 anew",bar.Impact.Consequences);
        Assert.Equal("Apply",bar.Primary.Label);
    }
    [Fact]
    public void FolderChangesAreToldFolderByFolder()
    {
        WarpInputFolder one=new(){Number=1,Path="/data/grid1",Pattern="*.eer"},two=new(){Number=2,Path="/data/grid2",Pattern="*.eer"};
        string Json(params WarpInputFolder[] folders)=>System.Text.Json.JsonSerializer.Serialize(new ValueList<WarpInputFolder>(folders),SettingJson.Options);
        Assert.Equal("the movie folder pattern *.eer → *.tiff",WarpSetupModel.FoldersChange(Json(one),Json(one with{Pattern="*.tiff"})));
        Assert.Equal("folder 1 gain reference none → .../gain.mrc; folder 2 removed",
            WarpSetupModel.FoldersChange(Json(one,two),Json(one with{GainPath="/refs/gain.mrc"},two with{Removed=true})));
        Assert.Equal("folder 2 deleted",WarpSetupModel.FoldersChange(Json(one,two),Json(one)));
    }
    [Fact]
    public void ABarShowsFourChangesAndCountsTheRestByPage()
    {
        using var f=new WarpSessionFixture();var s=f.Session.Settings;
        f.Session.EditDraft([
            new DraftPatch(nameof(WarpSettings.TotalDose),s.TotalDose+10),new DraftPatch(nameof(WarpSettings.Pixel),s.Pixel*2),
            new DraftPatch(nameof(WarpSettings.TargetPixelSize),s.TargetPixelSize*2),new DraftPatch(nameof(WarpSettings.EpuOpticsGroups),!s.EpuOpticsGroups),
            new DraftPatch(nameof(WarpSettings.Denoise),!s.Denoise),new DraftPatch(nameof(WarpSettings.TrainCount),s.TrainCount+1)]);
        var bar=WarpSetupModel.Bar(f.Session.Setup,1,true,null);
        Assert.Equal(4,bar.Items.Count);Assert.Equal(6,bar.ChangeCount);Assert.StartsWith("+ 2 more: ",bar.More);
    }
    [Fact]
    public void AStoppedSessionWithNothingProcessedStartsWithItsDraft()
    {
        var draft=new WarpSettings();
        var setup=WarpSetupStatus.Empty with{Draft=draft,DraftVersion=3,Impact=WarpImpact.None,Start=new(true,StartGate.ApplyAndStart,"")};
        var bar=WarpSetupModel.Bar(setup,1,false,"Select a queue in Queue & workers.");
        Assert.Equal((StartGate.ApplyAndStart,"Select a queue in Queue & workers."),(bar.Primary.Label,bar.Primary.Blocked));Assert.Equal(3,bar.Version);
        // Running, the same draft applies.
        Assert.Equal(("Apply",(string?)null),(WarpSetupModel.Bar(setup,1,true,null).Primary.Label,WarpSetupModel.Bar(setup,1,true,null).Primary.Blocked));
    }
}
