using Avalonia.Media;
using lively.Tests.Fakes;

namespace lively.Tests;

public sealed class WallpaperPropertiesViewModelTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly FakeCoreClient core = new();
    private readonly string folder;
    private readonly WallpaperPropertiesViewModel vm;

    public WallpaperPropertiesViewModelTests()
    {
        folder = WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props");
        core.Properties["DP-1"] = WallpaperFixture.LivelyPropertiesSample;
        vm = new WallpaperPropertiesViewModel(core, a => a(), TimeSpan.FromMilliseconds(20));
    }

    public void Dispose() => tmp.Dispose();

    private async Task OpenAsync()
    {
        await vm.OpenAsync("DP-1", folder, "Props");
        Assert.True(vm.IsOpen, vm.StatusMessage);
        core.Calls.Clear();
    }

    private T Item<T>(string name) where T : LivelyPropertyItem => Assert.IsType<T>(vm.Items.Single(x => x.Name == name));

    private IEnumerable<(string, string, string)> Sets => core.Calls.Where(c => c.Method == "SetWallpaperProperty");

    [Fact]
    public async Task Open_BuildsItemsInFileOrder()
    {
        await OpenAsync();

        Assert.Equal(["info", "speed", "glow", "mode", "tint", "caption", "bg", "zoom", "scale", "shuffle"], vm.Items.Select(x => x.Name));
        Assert.Equal(
            [typeof(LabelItem), typeof(SliderItem), typeof(CheckboxItem), typeof(DropdownItem), typeof(ColorItem),
             typeof(TextItem), typeof(FolderDropdownItem), typeof(SliderItem), typeof(DropdownItem), typeof(ButtonItem)],
            vm.Items.Select(x => x.GetType()));
        Assert.Equal("Props", vm.Title);
        Assert.Equal("DP-1", vm.DisplayId);
        Assert.Null(vm.StatusMessage);

        Assert.Equal("Sample wallpaper settings", Item<LabelItem>("info").Value);
        var speed = Item<SliderItem>("speed");
        Assert.Equal((50d, 0d, 100d, 1d, "Speed", "Animation speed"), (speed.Value, speed.Min, speed.Max, speed.Step, speed.Text, speed.Help));
        Assert.True(Item<CheckboxItem>("glow").IsChecked);
        Assert.Equal(["a", "b", "c"], Item<DropdownItem>("mode").Items);
        Assert.Equal(1, Item<DropdownItem>("mode").SelectedIndex);
        Assert.Equal(Color.FromRgb(0xFF, 0x88, 0x00), Item<ColorItem>("tint").Color);
        Assert.Equal("hello", Item<TextItem>("caption").Value);
        Assert.Equal("one.jpg", Item<FolderDropdownItem>("bg").SelectedFile);
        var zoom = Item<SliderItem>("zoom");
        Assert.Equal((1.5, 0.5, 3d, 1d, "zoom"), (zoom.Value, zoom.Min, zoom.Max, zoom.Step, zoom.Text));
        Assert.Null(zoom.Help);
        Assert.Equal(0, Item<DropdownItem>("scale").SelectedIndex);
        Assert.Equal("Shuffle now", Item<ButtonItem>("shuffle").Label);
        Assert.Equal("Shuffle", Item<ButtonItem>("shuffle").Text);
    }

    [Fact]
    public async Task Open_DoesNotWriteTheLoadedValues()
    {
        await vm.OpenAsync("DP-1", folder, "Props");
        await vm.WhenWritesDoneAsync();

        Assert.Equal([("GetWallpaperProperties", "DP-1", "")], core.Calls);
    }

    [Fact]
    public async Task Slider_IsWrittenOnceAfterDebounce()
    {
        await OpenAsync();
        var speed = Item<SliderItem>("speed");

        speed.Value = 60;
        speed.Value = 75;
        Assert.Equal("75", speed.ValueText);
        Assert.Empty(Sets);

        await vm.WhenWritesDoneAsync();

        Assert.Equal([("SetWallpaperProperty", "DP-1", "speed=75")], Sets);
    }

    [Fact]
    public async Task Slider_WritesFractionsWithoutRoundingNoise()
    {
        await OpenAsync();

        Item<SliderItem>("zoom").Value = 0.1 + 0.2 + 2; // 2.3000000000000003

        await vm.WhenWritesDoneAsync();
        Assert.Equal([("SetWallpaperProperty", "DP-1", "zoom=2.3")], Sets);
    }

    [Fact]
    public async Task Checkbox_IsWrittenAtOnce()
    {
        await OpenAsync();

        Item<CheckboxItem>("glow").IsChecked = false;

        Assert.Equal([("SetWallpaperProperty", "DP-1", "glow=false")], Sets);
        await vm.WhenWritesDoneAsync();
        Assert.Single(Sets);
    }

    [Fact]
    public async Task Dropdown_WritesTheIndex()
    {
        await OpenAsync();

        Item<DropdownItem>("mode").SelectedIndex = 2;
        Item<DropdownItem>("scale").SelectedIndex = -1; // the ComboBox while its items change

        Assert.Equal([("SetWallpaperProperty", "DP-1", "mode=2")], Sets);
    }

    [Fact]
    public async Task Text_IsWrittenAsJsonStringAfterDebounce()
    {
        await OpenAsync();
        var caption = Item<TextItem>("caption");

        caption.Value = "say \"hi\"";
        Assert.Empty(Sets);
        await vm.WhenWritesDoneAsync();

        Assert.Equal([("SetWallpaperProperty", "DP-1", "caption=\"say \\\"hi\\\"\"")], Sets);
    }

    [Fact]
    public async Task FolderDropdown_ListsMatchingFilesOnly()
    {
        await OpenAsync();

        Assert.Equal(["one.jpg", "two.png"], Item<FolderDropdownItem>("bg").Files);
    }

    [Fact]
    public async Task FolderDropdown_UsesThePropertiesFolder()
    {
        await vm.OpenAsync("DP-1", "/elsewhere", "Props", propertiesFolder: folder);

        Assert.Equal(["one.jpg", "two.png"], Item<FolderDropdownItem>("bg").Files);
    }

    [Fact]
    public async Task FolderDropdown_WritesTheFileName()
    {
        await OpenAsync();
        var bg = Item<FolderDropdownItem>("bg");

        bg.SelectedFile = "two.png";
        bg.SelectedFile = null; // the ComboBox while its items change

        Assert.Equal([("SetWallpaperProperty", "DP-1", "bg=\"two.png\"")], Sets);
    }

    [Fact]
    public async Task Color_WritesHexUpperCase()
    {
        await OpenAsync();
        var tint = Item<ColorItem>("tint");

        tint.Color = Color.FromArgb(0x80, 0x00, 0xFF, 0x00);
        await vm.WhenWritesDoneAsync();

        Assert.Equal([("SetWallpaperProperty", "DP-1", "tint=\"#00FF00\"")], Sets);
    }

    [Fact]
    public async Task Button_SendsNull()
    {
        await OpenAsync();

        Item<ButtonItem>("shuffle").PressCommand.Execute(null);
        await vm.WhenWritesDoneAsync();

        Assert.Equal([("SetWallpaperProperty", "DP-1", "shuffle=null")], Sets);
    }

    [Fact]
    public async Task WriteError_GoesToStatusMessage()
    {
        await OpenAsync();
        core.CallError = new Tmds.DBus.Protocol.DBusErrorReplyException(lively.Ipc.CoreErrors.InvalidProperty, "not accepted");

        Item<CheckboxItem>("glow").IsChecked = false;
        await vm.WhenWritesDoneAsync();

        Assert.Equal("Could not change \"Glow\": not accepted", vm.StatusMessage);
        Assert.True(vm.IsOpen);
    }

    [Fact]
    public async Task RestoreDefault_CallsResetAndReloads()
    {
        await OpenAsync();
        Item<SliderItem>("speed").Value = 90; // still waiting for the debounce: dropped by the reset
        var speed = Item<SliderItem>("speed");

        await vm.RestoreDefaultCommand.ExecuteAsync(null);
        await vm.WhenWritesDoneAsync();

        Assert.Equal([("ResetWallpaperProperties", "DP-1", ""), ("GetWallpaperProperties", "DP-1", "")], core.Calls);
        Assert.Same(speed, Item<SliderItem>("speed"));
        Assert.Equal(50, speed.Value);
    }

    [Fact]
    public async Task ForeignChange_ReloadsWithoutWritingBack()
    {
        await OpenAsync();
        var speed = Item<SliderItem>("speed");
        var notified = new List<string?>();
        speed.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        core.Properties["DP-1"] = WallpaperFixture.LivelyPropertiesSample
            .Replace("\"value\": 50", "\"value\": 10")
            .Replace("\"value\": true", "\"value\": false");
        core.RaiseWallpaperPropertiesChanged("DP-1");
        await vm.WhenWritesDoneAsync();

        Assert.Same(speed, Item<SliderItem>("speed"));
        Assert.Equal(10, speed.Value);
        Assert.Equal("10", speed.ValueText);
        Assert.Contains(nameof(SliderItem.Value), notified);
        Assert.False(Item<CheckboxItem>("glow").IsChecked);
        Assert.Empty(Sets);
    }

    [Fact]
    public async Task ForeignChange_KeepsAValueTheUserIsStillChanging()
    {
        await OpenAsync();
        var speed = Item<SliderItem>("speed");

        speed.Value = 80;
        // The echo of an earlier write arrives while the drag waits for the debounce.
        core.Properties["DP-1"] = WallpaperFixture.LivelyPropertiesSample.Replace("\"value\": 50", "\"value\": 70");
        core.RaiseWallpaperPropertiesChanged("DP-1");

        Assert.Equal(80, speed.Value);
        await vm.WhenWritesDoneAsync();
        Assert.Equal([("SetWallpaperProperty", "DP-1", "speed=80")], Sets);
    }

    [Fact]
    public async Task ChangeOnAnotherDisplay_IsIgnored()
    {
        await OpenAsync();

        core.RaiseWallpaperPropertiesChanged("DP-2");

        Assert.Empty(core.Calls);
    }

    [Fact]
    public async Task WallpaperReplaced_ClosesPanel()
    {
        await OpenAsync();
        Item<SliderItem>("speed").Value = 90; // belongs to the old wallpaper

        core.RaiseWallpaperChanged("DP-1", "/library/other");
        await vm.WhenWritesDoneAsync();

        Assert.False(vm.IsOpen);
        Assert.Empty(vm.Items);
        Assert.Contains("replaced", vm.StatusMessage);
        Assert.Empty(Sets);
    }

    [Fact]
    public async Task WallpaperClosed_ClosesPanel()
    {
        await OpenAsync();

        core.RaiseWallpaperChanged("DP-1", null);

        Assert.False(vm.IsOpen);
        Assert.Contains("closed", vm.StatusMessage);
    }

    [Fact]
    public async Task WallpaperChangedElsewhere_KeepsThePanel()
    {
        await OpenAsync();

        core.RaiseWallpaperChanged("DP-2", "/library/other");

        Assert.True(vm.IsOpen);
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public async Task Close_HidesThePanel()
    {
        await OpenAsync();

        vm.CloseCommand.Execute(null);

        Assert.False(vm.IsOpen);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public async Task ClientError_GoesToStatusMessage()
    {
        await vm.OpenAsync("DP-2", folder, "Props");

        Assert.False(vm.IsOpen);
        Assert.Empty(vm.Items);
        Assert.Equal("Could not read the properties of \"Props\": No wallpaper with properties on display \"DP-2\".", vm.StatusMessage);
    }

    [Fact]
    public async Task InvalidJson_GoesToStatusMessage()
    {
        core.Properties["DP-1"] = "[1, 2]";

        await vm.OpenAsync("DP-1", folder, "Props");

        Assert.False(vm.IsOpen);
        Assert.Contains("must be a JSON object", vm.StatusMessage);
    }
}
