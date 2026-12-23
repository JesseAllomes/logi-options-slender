using Slender.Settings.Logic;

namespace Slender.Tests.Settings;

public sealed class UiStateSizeTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "slender-ui-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose()
    {
        if (File.Exists(_file)) File.Delete(_file);
    }

    [Fact]
    public void An_older_short_window_grows_to_the_taller_default_once()
    {
        File.WriteAllText(_file, """{"Width":1160,"Height":700}""");
        UiState s = UiState.Load(_file);
        Assert.Equal(UiState.DefaultHeight, s.Height);
        s.Height = 880; // the user makes it shorter again afterwards: that is kept
        s.Save(_file);
        Assert.Equal(880, UiState.Load(_file).Height);
    }

    [Fact]
    public void A_taller_remembered_window_is_kept()
    {
        File.WriteAllText(_file, """{"Width":1160,"Height":1100}""");
        Assert.Equal(1100, UiState.Load(_file).Height);
    }

    [Fact]
    public void New_windows_open_at_the_taller_default() => Assert.Equal(UiState.DefaultHeight, new UiState().Height);

    [Fact]
    public void A_held_file_is_not_written_over_with_defaults()
    {
        new UiState { Height = 1000, HiddenShortcuts = ["one"] }.Save(_file);
        UiState unread;
        using (new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.None)) unread = UiState.Load(_file);
        Assert.Empty(unread.HiddenShortcuts);
        unread.Save(_file);

        UiState next = UiState.Load(_file);
        Assert.Equal(["one"], next.HiddenShortcuts);
        next.HiddenShortcuts.Add("two");
        next.Save(_file);
        Assert.Equal(["one", "two"], UiState.Load(_file).HiddenShortcuts);
        Assert.Equal(1000, UiState.Load(_file).Height);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("null")]
    [InlineData("{\"HiddenShortcuts\":null}")]
    public void A_missing_or_damaged_file_starts_with_defaults_and_is_saved_over(string text)
    {
        UiState missing = UiState.Load(_file);
        missing.Save(_file);
        Assert.True(File.Exists(_file));
        File.WriteAllText(_file, text);
        UiState damaged = UiState.Load(_file);
        Assert.Empty(damaged.HiddenShortcuts);
        damaged.HiddenShortcuts.Add("one");
        damaged.Save(_file);
        Assert.Equal(["one"], UiState.Load(_file).HiddenShortcuts);
    }
}
