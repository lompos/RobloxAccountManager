using Ram.Core;

namespace Ram.Guard.Tests;

public sealed class FrameRateLimitTests : IDisposable
{
    private const string Sample = "<roblox version=\"4\">\n\t<Item class=\"UserGameSettings\">\n\t\t<Properties>\n\t\t\t<string name=\"Text\">ä &amp; ö</string>\n" +
        "\t\t\t<int name=\"FramerateCap\">240</int>\n\t\t\t<bool name=\"Fullscreen\">true</bool>\n\t\t</Properties>\n\t</Item>\n</roblox>\n";

    private readonly string _folder = Directory.CreateTempSubdirectory("ram-fps-").FullName;
    private readonly AppSettings _settings = new() { LimitFps = true, FpsLimit = 15 };
    private readonly FrameRateLimit _limit;

    public FrameRateLimitTests()
    {
        _limit = new FrameRateLimit(new RobloxConfig(), _folder);
        File.WriteAllText(FilePath, Sample);
    }

    private string FilePath => Path.Combine(_folder, "GlobalBasicSettings_13.xml");
    private string Text { get => File.ReadAllText(FilePath); set => File.WriteAllText(FilePath, value); }

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(_folder)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_folder, true);
    }

    private static string With(string cap) => Sample.Replace(">240<", $">{cap}<");

    [Fact]
    public void Only_the_frame_rate_changes()
    {
        Assert.True(_limit.Apply(_settings, clientsRunning: false));
        Assert.Equal(With("15"), Text);
        Assert.Single(Directory.GetFiles(_folder));
        Assert.False(_limit.Apply(_settings, clientsRunning: false));
    }

    [Fact]
    public void Nothing_is_touched_while_the_limit_was_never_used()
    {
        _settings.LimitFps = false;
        Assert.False(_limit.Apply(_settings, clientsRunning: false));
        Assert.Equal(Sample, Text);
    }

    [Fact]
    public void Turning_it_off_brings_the_old_value_back_even_after_changing_the_limit()
    {
        _limit.Apply(_settings, false);
        _settings.FpsLimit = 30;
        _limit.Apply(_settings, false);
        Assert.Equal(With("30"), Text);
        _settings.LimitFps = false;
        _limit.Apply(_settings, false);
        Assert.Equal(Sample, Text);
    }

    [Fact]
    public void Client_that_writes_the_limit_back_when_it_closes_does_not_make_it_permanent()
    {
        _limit.Apply(_settings, false);
        _settings.LimitFps = false;
        _limit.Apply(_settings, clientsRunning: true);
        Text = With("15"); // Roblox saves its settings on exit.
        _limit.Apply(_settings, false);
        Assert.Equal(Sample, Text);
        Text = With("15"); // Now it is a choice of the user.
        _limit.Apply(_settings, false);
        Assert.Equal(With("15"), Text);
    }

    [Fact]
    public void Value_chosen_in_Roblox_while_limited_is_the_one_that_comes_back()
    {
        _limit.Apply(_settings, false);
        Text = With("120");
        _limit.Apply(_settings, false);
        Assert.Equal(With("15"), Text);
        _settings.LimitFps = false;
        _limit.Apply(_settings, false);
        Assert.Equal(With("120"), Text);
    }

    [Fact]
    public void Older_limit_written_by_a_closing_client_is_not_taken_for_a_choice_of_the_user()
    {
        _limit.Apply(_settings, false);
        _settings.FpsLimit = 30;
        _limit.Apply(_settings, true);
        Text = With("15");
        _limit.Apply(_settings, false);
        Assert.Equal(With("30"), Text);
        _settings.LimitFps = false;
        _limit.Apply(_settings, false);
        Assert.Equal(Sample, Text);
    }

    [Fact]
    public void Missing_entry_is_added()
    {
        Text = Sample.Replace("\t\t\t<int name=\"FramerateCap\">240</int>\n", "");
        _limit.Apply(_settings, false);
        Assert.Contains("\t\t\t<bool name=\"Fullscreen\">true</bool>\n\t\t\t<int name=\"FramerateCap\">15</int>\n\t\t</Properties>", Text);
        _settings.LimitFps = false;
        _limit.Apply(_settings, false);
        Assert.Contains(">60</int>", Text);
    }

    [Fact]
    public void Write_protected_file_is_changed_and_stays_write_protected()
    {
        File.SetAttributes(FilePath, FileAttributes.ReadOnly);
        _limit.Apply(_settings, false);
        Assert.Equal(With("15"), Text);
        Assert.True(File.GetAttributes(FilePath).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void Newest_player_file_is_used_and_Studio_stays_untouched()
    {
        var studio = Path.Combine(_folder, "GlobalBasicSettings_13_Studio.xml");
        var newer = Path.Combine(_folder, "GlobalBasicSettings_14.xml");
        File.WriteAllText(studio, Sample);
        File.WriteAllText(newer, Sample);
        _limit.Apply(_settings, false);
        Assert.Equal(Sample, File.ReadAllText(studio));
        Assert.Equal(With("15"), File.ReadAllText(newer));
    }

    [Fact]
    public void Damaged_file_is_left_alone()
    {
        Text = "<roblox><Properties><int name=\"FramerateCap\">240</int>";
        Assert.Equal(ErrorCode.Unknown, Assert.Throws<RamException>(() => _limit.Apply(_settings, false)).Code);
        Assert.Contains(">240<", Text);
    }

    [Fact]
    public void Missing_file_is_explained_only_when_a_limit_is_wanted()
    {
        File.Delete(FilePath);
        Assert.Throws<RamException>(() => _limit.Apply(_settings, false));
        _settings.LimitFps = false;
        Assert.False(_limit.Apply(_settings, false));
    }
}